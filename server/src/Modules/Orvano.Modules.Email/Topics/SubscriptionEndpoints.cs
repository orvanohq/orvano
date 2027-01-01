using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Modules.Email.Persistence;
using Orvano.Wire.Errors;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Email.Topics;

/// <summary>One topic the signed in user may see.</summary>
/// <param name="Topic">The topic's key, such as <c>news</c>.</param>
/// <param name="Name">Its name.</param>
/// <param name="Description">What the user gets from it, or <see langword="null"/>.</param>
/// <param name="Subscribed">Whether the user is subscribed now.</param>
internal sealed record EmailSubscription(string Topic, string Name, string? Description, bool Subscribed)
{
    public static EmailSubscription From(Topic topic, bool subscribed) => new(topic.Key, topic.Name, topic.Description, subscribed);
}

/// <summary>A topic to subscribe to.</summary>
internal sealed class SubscribeRequest
{
    /// <summary>The topic's key, such as <c>news</c>.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Topic { get; init; }
}

/// <summary>
/// The signed in user's own topic subscriptions (spec 0054, AC-4 to AC-6): <c>client</c> operations a user's access
/// token calls from the app. Any other caller gets <c>403</c>.
/// </summary>
internal static class SubscriptionEndpoints
{
    private static readonly ErrorDefinition[] ProjectCodes = [ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound];

    public static void Map(RouteGroupBuilder subscriptions)
    {
        subscriptions.MapGet("", ListAsync).RequiresNoScope()
            .WithName("email_subscription.list")
            .WithSummary("List the email topics the signed in user may join, and whether they are subscribed to each.")
            .WithErrors(ProjectCodes);
        subscriptions.MapPost("", SubscribeAsync).RequiresNoScope()
            .WithName("email_subscription.subscribe")
            .WithSummary("Subscribe the signed in user to an email topic.")
            .WithErrors([.. ProjectCodes, EmailErrors.TopicNotFound]);
        subscriptions.MapDelete("/{topic}", UnsubscribeAsync).RequiresNoScope()
            .WithName("email_subscription.unsubscribe")
            .WithSummary("Unsubscribe the signed in user from an email topic. Nobody but the user can subscribe them again.")
            .WithErrors([.. ProjectCodes, EmailErrors.TopicNotFound]);
    }

    private static async Task<Results<Ok<Page<EmailSubscription>>, ProblemResult>> ListAsync(
        PageRequest page,
        ITenantContext tenant,
        IEndUserClaims claims,
        NpgsqlDataSource database,
        CancellationToken cancellationToken)
    {
        if (claims.Current is not { } user)
        {
            return OnlyUsers();
        }

        var after = page.AfterKeys(1) is { } keys ? TopicEndpoints.StringKey(keys[0]) : null;
        var project = TopicEndpoints.ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var rows = await SubscriptionStore.ListForUserAsync(connection, transaction, project, user.UserId, after, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(r => new EmailSubscription(r.Key, r.Name, r.Description, r.Subscribed))], s => [s.Topic]));
    }

    private static async Task<Results<Ok<EmailSubscription>, ProblemResult>> SubscribeAsync(
        SubscribeRequest request,
        ITenantContext tenant,
        IEndUserClaims claims,
        NpgsqlDataSource database,
        SubscriptionChanges changes,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (claims.Current is not { } user)
        {
            return OnlyUsers();
        }

        var project = TopicEndpoints.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var topic = TopicRules.IsKey(request.Topic)
            ? await TopicStore.FindAsync(connection, transaction, project, request.Topic, "FOR SHARE", cancellationToken).ConfigureAwait(false)
            : null;

        // AC-5: a topic that is not self service looks the same as one that does not exist.
        if (topic is null || !topic.SelfService)
        {
            return TopicEndpoints.NotFound(request.Topic);
        }

        var result = await changes.ApplyAsync(connection, transaction, tenant.OrganizationId, project, topic, user.UserId, SubscriptionAction.Subscribe,
            ChangedBy.User, now, cancellationToken).ConfigureAwait(false);
        if (result.Outcome != SubscriptionOutcome.Changed)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        }

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(EmailSubscription.From(topic, true));
    }

    private static async Task<Results<NoContent, ProblemResult>> UnsubscribeAsync(
        [FromRoute(Name = "topic")] string key,
        ITenantContext tenant,
        IEndUserClaims claims,
        NpgsqlDataSource database,
        SubscriptionChanges changes,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        EmailMetrics metrics,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (claims.Current is not { } user)
        {
            return OnlyUsers();
        }

        var project = TopicEndpoints.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var topic = await TopicStore.FindAsync(connection, transaction, project, key, "FOR SHARE", cancellationToken).ConfigureAwait(false);

        // AC-6: leaving works on every topic the user can see: a self service one, and any they have a row on. Another
        // looks the same as one that does not exist, as when subscribing. The link in an email does not pass here.
        if (topic is null
            || (!topic.SelfService && await SubscriptionStore.LockAsync(connection, transaction, topic.Id, user.UserId, cancellationToken).ConfigureAwait(false) is null))
        {
            return TopicEndpoints.NotFound(key);
        }

        var result = await changes.ApplyAsync(connection, transaction, tenant.OrganizationId, project, topic, user.UserId, SubscriptionAction.OptOut,
            ChangedBy.User, now, cancellationToken).ConfigureAwait(false);
        if (result.Outcome != SubscriptionOutcome.Changed)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        }

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == SubscriptionOutcome.Changed && !dryRun.Active)
        {
            metrics.Unsubscribed(ChangedBy.User);
        }

        return ApiResults.NoContent();
    }

    private static ProblemResult OnlyUsers() => PlatformErrors.AuthForbidden.Problem("Only a signed in user may call this.");
}
