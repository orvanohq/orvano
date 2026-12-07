using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>Names the logger of the provider endpoints.</summary>
internal sealed class OAuthProviderEndpointsLog;

/// <summary>
/// <c>/v1/oauth_providers</c> (spec 0022, "API surface"): read, save and remove the project's Google and Apple sign in
/// settings. Any member reads; a developer or admin changes. No answer ever holds a secret.
/// </summary>
internal static partial class OAuthProviderEndpoints
{
    public static void Map(RouteGroupBuilder providers)
    {
        providers.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("oauth_provider.list")
            .WithSummary("List the project's two sign in providers, Google first, each with its settings or configured: false, and the callback URL to register at the provider.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound);

        providers.MapGet("/{provider}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("oauth_provider.get")
            .WithSummary("Get one of the project's sign in providers, google or apple. The secret is never returned.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound);

        providers.MapPatch("/{provider}", UpdateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("oauth_provider.update")
            .WithSummary("Save the project's Google or Apple sign in settings. The first save needs client_id and client_secret for google, or client_id, apple_team_id, apple_key_id and apple_private_key for apple; later saves change only the fields sent.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AccessErrors.CsrfFailed);

        providers.MapDelete("/{provider}", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("oauth_provider.delete")
            .WithSummary("Remove the project's settings for a sign in provider and its saved secret. Users can no longer sign in with it; their linked accounts stay.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AccessErrors.CsrfFailed);
    }

    private static async Task<Results<Ok<Page<OAuthProviderBody>>, ProblemResult>> ListAsync(
        PageRequest page,
        HttpContext context,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IOptions<AuthOptions> options,
        CancellationToken cancellationToken)
    {
        var skip = 0;
        if (page.AfterKeys(1) is { } after)
        {
            if (after[0].ValueKind != JsonValueKind.String || !OAuthProviderNames.TryParse(after[0].GetString(), out var last))
            {
                throw PageRequest.InvalidCursor();
            }

            skip = OAuthProviderNames.All.ToList().IndexOf(last) + 1;
        }

        var (projectId, _) = UserEndpoints.Tenant(tenant);
        Dictionary<string, OAuthProvider> rows;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            rows = await OAuthProviderStore.ReadAllAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var bodies = OAuthProviderNames.All.Skip(skip).Take(page.Limit + 1)
            .Select(name => OAuthProviderBody.From(name, rows.GetValueOrDefault(name), OAuthCallbackUrl.For(options.Value.OAuth, context.Request, name)))
            .ToList();
        return TypedResults.Ok(page.ToPage(bodies, body => [body.Provider]));
    }

    private static async Task<Results<Ok<OAuthProviderBody>, ProblemResult>> GetAsync(
        [FromRoute(Name = "provider")] string provider,
        HttpContext context,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IOptions<AuthOptions> options,
        CancellationToken cancellationToken)
    {
        if (!OAuthProviderNames.TryParse(provider, out var name))
        {
            return PlatformErrors.ValidationFailed.Problem(OAuthProviderRules.UnknownProvider(provider));
        }

        var (projectId, _) = UserEndpoints.Tenant(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var row = await OAuthProviderStore.ReadAsync(connection, transaction, projectId, name, forUpdate: false, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(OAuthProviderBody.From(name, row, OAuthCallbackUrl.For(options.Value.OAuth, context.Request, name)));
    }

    private static async Task<Results<Ok<OAuthProviderBody>, ProblemResult>> UpdateAsync(
        [FromRoute(Name = "provider")] string provider,
        UpdateOAuthProviderRequest request,
        HttpContext context,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        ISecretProtector secrets,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        IOptions<AuthOptions> options,
        TimeProvider time,
        ILogger<OAuthProviderEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!OAuthProviderNames.TryParse(provider, out var name))
        {
            return PlatformErrors.ValidationFailed.Problem(OAuthProviderRules.UnknownProvider(provider));
        }

        var (projectId, organizationId) = UserEndpoints.Tenant(tenant);
        var callbackUrl = OAuthCallbackUrl.For(options.Value.OAuth, context.Request, name);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return UserSessions.SessionStarter.ProjectGone(projectId);
        }

        await OAuthProviderStore.LockAsync(connection, transaction, projectId, name, cancellationToken).ConfigureAwait(false);
        var current = await OAuthProviderStore.ReadAsync(connection, transaction, projectId, name, forUpdate: true, cancellationToken).ConfigureAwait(false);
        var errors = new List<FieldError>();
        var draft = OAuthProviderRules.Apply(name, current, request, errors);
        if (draft is null)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        if (draft.Changed.Count == 0)
        {
            // Nothing to change: nothing to write, and a retry with the same key answers the same.
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(OAuthProviderBody.From(name, current, callbackUrl));
        }

        var secret = draft.NewSecret is { } fresh
            ? await secrets.ProtectAsync(SecretScope.ForProject(projectId), OAuthProviderNames.SecretPurpose(name), fresh, name, cancellationToken).ConfigureAwait(false)
            : current!.Secret;
        var saved = new OAuthProvider(projectId, name, draft.Enabled, draft.ClientId, secret, draft.AppleTeamId, draft.AppleKeyId, draft.NativeClientIds,
            current?.CreatedAt ?? now, now);
        await OAuthProviderStore.SaveAsync(connection, transaction, saved, cancellationToken).ConfigureAwait(false);

        IReadOnlyList<(string Name, object? Value)>? before = null;
        IReadOnlyList<(string Name, object? Value)> after = saved.AuditFields();
        if (current is not null)
        {
            var old = current.AuditFields();
            var differs = after.Where((field, i) => !SameValue(field.Value, old[i].Value)).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            before = [.. old.Where(f => differs.Contains(f.Name))];
            after = [.. after.Where(f => differs.Contains(f.Name))];
        }

        after = [.. after, ("secret_changed", draft.NewSecret is not null)];
        await outbox.WriteAsync(connection, transaction, OAuthProviderUpdated.Definition, organizationId, projectId, null,
            new OAuthProviderUpdated(projectId, name, saved.Enabled, saved.ClientId, draft.Changed), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(OAuthProviderUpdated.Type, "oauth_provider", name,
            AuditDiff.Of(before, after), organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            LogSaved(logger, name, projectId, saved.Enabled);
        }

        return TypedResults.Ok(OAuthProviderBody.From(name, saved, callbackUrl));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "provider")] string provider,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        ILogger<OAuthProviderEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        if (!OAuthProviderNames.TryParse(provider, out var name))
        {
            return PlatformErrors.ValidationFailed.Problem(OAuthProviderRules.UnknownProvider(provider));
        }

        var (projectId, organizationId) = UserEndpoints.Tenant(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return UserSessions.SessionStarter.ProjectGone(projectId);
        }

        await OAuthProviderStore.LockAsync(connection, transaction, projectId, name, cancellationToken).ConfigureAwait(false);
        var current = await OAuthProviderStore.ReadAsync(connection, transaction, projectId, name, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return ApiResults.NoContent();
        }

        await OAuthProviderStore.DeleteAsync(connection, transaction, projectId, name, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, OAuthProviderDeleted.Definition, organizationId, projectId, null,
            new OAuthProviderDeleted(projectId, name), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(OAuthProviderDeleted.Type, "oauth_provider", name,
            AuditDiff.Of(current.AuditFields(), null), organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            LogRemoved(logger, name, projectId);
        }

        return ApiResults.NoContent();
    }

    // A list field (native_client_ids) compares by its items, every other field by value.
    private static bool SameValue(object? a, object? b) => a is IEnumerable<string> left && b is IEnumerable<string> right
        ? left.SequenceEqual(right, StringComparer.Ordinal)
        : Equals(a, b);

    [LoggerMessage(Level = LogLevel.Information, Message = "Saved the {Provider} sign in settings of the project {ProjectId} (enabled: {Enabled})")]
    private static partial void LogSaved(ILogger logger, string provider, ProjectId projectId, bool enabled);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed the {Provider} sign in settings of the project {ProjectId}")]
    private static partial void LogRemoved(ILogger logger, string provider, ProjectId projectId);
}
