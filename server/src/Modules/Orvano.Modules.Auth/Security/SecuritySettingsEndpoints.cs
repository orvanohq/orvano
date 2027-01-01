using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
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
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Security;

/// <summary>Names the logger of the security settings endpoints.</summary>
internal sealed class SecuritySettingsEndpointsLog;

/// <summary>
/// <c>/v1/auth/security_settings</c> (spec 0026, "API surface"): read and change a project's auth limits, failed sign in
/// lock and password rules. Any member reads; a developer or admin changes.
/// </summary>
internal static partial class SecuritySettingsEndpoints
{
    public static void Map(RouteGroupBuilder settings)
    {
        settings.MapGet("", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("security_settings.get")
            .WithSummary("Get the project's auth limits, failed sign in lock and password rules, each with whether it is the instance default.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound);

        settings.MapPatch("", UpdateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("security_settings.update")
            .WithSummary("Change the project's auth limits, failed sign in lock or password rules. Only the settings sent change; null resets one to the instance default.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AccessErrors.CsrfFailed);
    }

    private static async Task<Ok<SecuritySettingsBody>> GetAsync(ITenantContext tenant, SecuritySettingsCache cache, CancellationToken cancellationToken)
    {
        var (projectId, _) = UserEndpoints.Tenant(tenant);
        var settings = await cache.LoadAsync(projectId, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(SecuritySettingsBody.From(settings));
    }

    private static async Task<Results<Ok<SecuritySettingsBody>, ProblemResult>> UpdateAsync(
        UpdateSecuritySettingsRequest request,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        SecuritySettingsCache cache,
        IOptions<AuthOptions> options,
        TimeProvider time,
        ILogger<SecuritySettingsEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (projectId, organizationId) = UserEndpoints.Tenant(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return UserSessions.SessionStarter.ProjectGone(projectId);
        }

        await SecuritySettingsStore.LockAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var dropped = new List<string>();
        var stored = await SecuritySettingsStore.ReadAsync(connection, transaction, projectId, forUpdate: true, dropped, cancellationToken).ConfigureAwait(false);
        var current = stored?.Overrides ?? SecurityOverrides.None;
        var before = SecuritySettings.Resolve(current, options.Value, stored?.UpdatedAt);
        var overrides = Apply(current, request);
        var changed = SecuritySettings.Changed(before, SecuritySettings.Resolve(overrides, options.Value, now));
        if (changed.Count == 0)
        {
            // No effective value changes and no override goes away: nothing to write, and a retry with the same key answers the same.
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(SecuritySettingsBody.From(before));
        }

        var after = SecuritySettings.Resolve(overrides, options.Value, now);
        await SecuritySettingsStore.SaveAsync(connection, transaction, projectId, overrides, now, cancellationToken).ConfigureAwait(false);
        var names = changed.ToHashSet(StringComparer.Ordinal);
        var oldFields = before.AuditFields().Where(f => names.Contains(f.Name)).ToList();
        var newFields = after.AuditFields().Where(f => names.Contains(f.Name)).ToList();
        await outbox.WriteAsync(connection, transaction, SecuritySettingsUpdated.Definition, organizationId, projectId, null,
            new SecuritySettingsUpdated(projectId, changed, Elements(oldFields), Elements(newFields)), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(SecuritySettingsUpdated.Type, "security_settings", projectId.ToString(),
            AuditDiff.Of(oldFields, newFields), organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            cache.Drop(projectId);
            LogUpdated(logger, projectId, changed);
        }

        return TypedResults.Ok(SecuritySettingsBody.From(after));
    }

    /// <summary>The merge patch of AC-2: a sent value sets its override, <c>null</c> removes it, a left out key keeps it.</summary>
    internal static SecurityOverrides Apply(SecurityOverrides current, UpdateSecuritySettingsRequest request)
    {
        var limits = new Dictionary<string, CountWindow>(current.Limits, StringComparer.Ordinal);
        if (request.Limits.HasValue)
        {
            if (request.Limits.Value is not { } sent)
            {
                limits.Clear();
            }
            else
            {
                foreach (var (name, value) in sent.Named())
                {
                    if (!value.HasValue)
                    {
                        continue;
                    }

                    if (value.Value is { Max: { } max, WindowSeconds: { } window })
                    {
                        limits[name] = new CountWindow(max, window);
                    }
                    else
                    {
                        limits.Remove(name);
                    }
                }
            }
        }

        var signInLock = current.SignInLock;
        if (request.SignInLock.HasValue)
        {
            signInLock = request.SignInLock.Value is { MaxFailures: { } failures, WindowSeconds: { } window } ? new CountWindow(failures, window) : null;
        }

        return new SecurityOverrides(
            limits,
            signInLock,
            request.PasswordMinLength.Or(current.PasswordMinLength),
            request.BreachedPasswordCheck.Or(current.BreachedPasswordCheck));
    }

    private static Dictionary<string, JsonElement> Elements(IEnumerable<(string Name, object? Value)> fields)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in fields)
        {
            JsonNode? node = value switch
            {
                JsonNode json => json,
                int number => JsonValue.Create(number),
                bool flag => JsonValue.Create(flag),
                _ => throw new InvalidOperationException($"The setting {name} has no JSON form."),
            };
            using var document = JsonDocument.Parse(node.ToJsonString());
            result[name] = document.RootElement.Clone();
        }

        return result;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Changed the auth security settings of the project {ProjectId}: {Changed}")]
    private static partial void LogUpdated(ILogger logger, ProjectId projectId, IReadOnlyList<string> changed);
}
