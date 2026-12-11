using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Email.Persistence;
using Orvano.Modules.Email.Topics;
using Orvano.Wire;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Email.Unsubscribe;

/// <summary>What an unsubscribe link is about.</summary>
/// <param name="ProjectName">The project's name.</param>
/// <param name="TopicName">The topic's name.</param>
/// <param name="Subscribed">Whether the user is still subscribed.</param>
internal sealed record UnsubscribeLink(string ProjectName, string TopicName, bool Subscribed);

/// <summary>
/// The unsubscribe link of a topic email (spec 0054, AC-19): anonymous <c>client</c> operations whose credential is the
/// token in the query. The token is verified before any database read and never logged; a <c>GET</c> changes nothing.
/// </summary>
internal static class UnsubscribeEndpoints
{
    public static void Map(RouteGroupBuilder unsubscribe)
    {
        unsubscribe.MapGet("", GetAsync).AllowAnonymous()
            .WithName("email_unsubscribe.get")
            .WithSummary("Read what an unsubscribe link from a topic email is about. Changes nothing.")
            .WithErrors(EmailErrors.UnsubscribeLinkInvalid);
        unsubscribe.MapPost("", ConfirmAsync).AllowAnonymous().IgnoresIdempotencyKey()
            .WithName("email_unsubscribe.confirm")
            .WithSummary("Unsubscribe the link's user from its topic. Takes an empty body, a JSON object or the one click form List-Unsubscribe=One-Click.")
            .WithErrors(EmailErrors.UnsubscribeLinkInvalid);
    }

    private static async Task<Results<Ok<UnsubscribeLink>, ProblemResult>> GetAsync(
        [Description("The token from the link.")][FromQuery(Name = "token")] string? token,
        IKeyedHash hash,
        IProjectDirectory projects,
        IEndUserDirectory users,
        NpgsqlDataSource database,
        CancellationToken cancellationToken)
    {
        if (UnsubscribeToken.Verify(hash, token) is not { } target
            || await projects.FindAsync(target.Project, cancellationToken).ConfigureAwait(false) is not { } project
            || !await UserExistsAsync(users, target, cancellationToken).ConfigureAwait(false))
        {
            return Invalid();
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, target.Project, cancellationToken).ConfigureAwait(false);
        var topic = await TopicStore.FindByIdAsync(connection, transaction, target.Topic, "", cancellationToken).ConfigureAwait(false);
        if (topic is null)
        {
            return Invalid();
        }

        var subscribed = await SubscriptionStore.IsSubscribedAsync(connection, transaction, topic.Id, target.User, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new UnsubscribeLink(project.Name, topic.Name, subscribed));
    }

    private static async Task<Results<Ok<UnsubscribeLink>, ProblemResult>> ConfirmAsync(
        [Description("The token from the link.")][FromQuery(Name = "token")] string? token,
        IKeyedHash hash,
        IProjectDirectory projects,
        IEndUserDirectory users,
        NpgsqlDataSource database,
        TenantContextHolder tenant,
        SubscriptionChanges changes,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        EmailMetrics metrics,
        IDryRunContext dryRun,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (UnsubscribeToken.Verify(hash, token) is not { } target
            || await projects.FindAsync(target.Project, cancellationToken).ConfigureAwait(false) is not { } project
            || !await UserExistsAsync(users, target, cancellationToken).ConfigureAwait(false))
        {
            return Invalid();
        }

        // The token stands for its user: every row this writes names them.
        if (tenant.IsSet)
        {
            return PlatformErrors.AuthForbidden.Problem("An unsubscribe link carries no other credential: the token is the credential.");
        }

        tenant.Set(new Actor(ActorType.User, target.User.Value, null), project.OrganizationId, project.Id);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, target.Project, cancellationToken).ConfigureAwait(false);
        var topic = await TopicStore.FindByIdAsync(connection, transaction, target.Topic, "FOR SHARE", cancellationToken).ConfigureAwait(false);
        if (topic is null)
        {
            return Invalid();
        }

        var result = await changes.ApplyAsync(connection, transaction, project.OrganizationId, project.Id, topic, target.User, SubscriptionAction.OptOut,
            ChangedBy.Link, now, cancellationToken).ConfigureAwait(false);
        if (result.Outcome != SubscriptionOutcome.Changed)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        }

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == SubscriptionOutcome.Changed && !dryRun.Active)
        {
            metrics.Unsubscribed(ChangedBy.Link);
        }

        return TypedResults.Ok(new UnsubscribeLink(project.Name, topic.Name, false));
    }

    private static async Task<bool> UserExistsAsync(IEndUserDirectory users, UnsubscribeTarget target, CancellationToken cancellationToken) =>
        (await users.FindRecipientsAsync(target.Project, [target.User], cancellationToken).ConfigureAwait(false)).Count > 0;

    private static ProblemResult Invalid() =>
        EmailErrors.UnsubscribeLinkInvalid.Problem("This unsubscribe link no longer works.", "The user can still leave the topic in the app.");
}
