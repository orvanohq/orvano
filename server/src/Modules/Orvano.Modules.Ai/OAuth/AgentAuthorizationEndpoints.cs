using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Ai.AgentTokens;
using Orvano.Modules.Ai.Persistence;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>
/// The consent operations of spec 0063 (AC-10 to AC-13): <c>/v1/agent_authorization</c>, for the console page
/// <c>/console/authorize/</c>. Each reads the request from <see cref="AgentAuthCookie"/>, so a request can be answered
/// only in the browser that started it. None carries an agent mark; approve refuses a CLI login.
/// </summary>
internal static partial class AgentAuthorizationEndpoints
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("", GetAsync)
            .RequiresSession()
            .WithName("agent_authorization.get")
            .WithSummary("Read the MCP client sign in waiting in this browser: which client asks, where it returns, and the scopes it asks for.")
            .WithErrors(OAuthErrors.NotFound);

        group.MapPost("/approve", ApproveAsync)
            .RequiresRole(ApiRole.Developer)
            .RefusesCliLogin()
            .RequiresProject()
            .WithSecretResponse()
            .WithName("agent_authorization.approve")
            .WithSummary("Approve the MCP client sign in waiting in this browser: the client gets an agent token in this project with the name, scopes, lifetime and dry run switch chosen here. Send the request_tag the read answered, so only the request the person saw is approved. Answers where to send the browser.")
            .WithErrors(OAuthErrors.NotFound, OAuthErrors.Decided, OAuthErrors.Changed, AiErrors.AgentTokenLimitReached, AccessErrors.CsrfFailed);

        group.MapPost("/deny", DenyAsync)
            .RequiresSession()
            .WithName("agent_authorization.deny")
            .WithSummary("Deny the MCP client sign in waiting in this browser. Answers where to send the browser.")
            .WithErrors(OAuthErrors.NotFound, OAuthErrors.Decided, AccessErrors.CsrfFailed);
    }

    private static async Task<Results<Ok<AgentAuthorizationRequestBody>, ProblemResult>> GetAsync(
        HttpContext context, NpgsqlDataSource database, ITenantContext tenant, IKeyedHash keyedHash, IOptionsMonitor<AiOptions> options, TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (!OAuthEndpoints.IsEnabled(options.CurrentValue))
        {
            return RouteNotFound(context);
        }

        if (AgentAuthCookie.HashOf(context.Request) is not { } hash)
        {
            return NotFound();
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var request = await OAuthRequestStore.FindAsync(connection, null, hash, forUpdate: false, cancellationToken).ConfigureAwait(false);
        if (request is not { Status: OAuthRequestStatuses.Pending } || request.ExpiresAt <= time.GetUtcNow()
            || await OAuthClients.GetAsync(connection, null, request.ClientId, cancellationToken).ConfigureAwait(false) is not { } client)
        {
            return NotFound();
        }

        var metadata = client.Kind == OAuthClientKinds.MetadataDocument;
        var suggested = string.Concat(client.Name.EnumerateRunes().Take(AgentToken.MaxNameLength).Select(r => r.ToString())).Trim();
        if (!AgentToken.IsValidName(suggested))
        {
            suggested = ClientNames.SuggestedFallback;
        }

        return TypedResults.Ok(new AgentAuthorizationRequestBody(
            new AgentAuthorizationClientBody(client.Id, metadata ? AsciiUrl(client.ClientId) : client.ClientId, client.Name, client.Kind),
            metadata ? new Uri(client.ClientId).IdnHost : null,
            metadata ? null : client.CreatedAt,
            request.RedirectUri,
            RedirectUris.OriginOf(request.RedirectUri),
            RedirectUris.IsLoopback(request.RedirectUri),
            request.RequestedScopes,
            suggested,
            request.Resource,
            AgentAuthorizationRequestBody.Ip(request.ClientIp),
            AgentAuthorizationRequestBody.Ip(tenant.ClientIp),
            request.CreatedAt,
            request.ExpiresAt,
            request.Status,
            OAuthSecrets.ConsentTag(keyedHash, request.HandleHash)));
    }

    private static async Task<Results<Ok<AgentAuthorizationDecisionBody>, ProblemResult>> ApproveAsync(
        ApproveAgentAuthorizationRequest body,
        HttpContext context,
        AiDbContext db,
        ITenantContext tenant,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IDryRunContext dryRun,
        [FromKeyedServices(RejectionLimiter.OAuthCodes)] RejectionLimiter codes,
        PublicUrl publicUrl,
        IKeyedHash keyedHash,
        IOptionsMonitor<AiOptions> options,
        AiMetrics metrics,
        TimeProvider time,
        ILogger<AgentAuthorizationLog> logger,
        CancellationToken cancellationToken)
    {
        var settings = options.CurrentValue;
        if (!OAuthEndpoints.IsEnabled(settings))
        {
            return RouteNotFound(context);
        }

        if (tenant.Actor is not { Type: ActorType.Account, Id: { } accountId })
        {
            return PlatformErrors.AuthForbidden.Problem("Only a person may approve a sign in.");
        }

        var projectId = AgentTokenEndpoints.ProjectOf(tenant);
        var organizationId = tenant.OrganizationId ?? throw new InvalidOperationException("An approve ran with no organization in the tenant context.");
        var approver = AccountId.From(accountId);
        var now = time.GetUtcNow();

        // The same rules and field errors as agent_token.create (spec 0033, AC-3), through the aggregate itself.
        var (grant, errors) = AgentToken.Issue(projectId, organizationId, body.Name, body.Scopes, body.ExpiresInSeconds, body.DryRunOnly ?? false, approver,
            AgentTokenSecret.Generate(), settings.AgentTokens.DefaultLifetime, settings.AgentTokens.MaxLifetime, now);
        if (grant is null)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors.Select(e => new FieldError("body", e.Field, e.Code, e.Reason))]);
        }

        if (AgentAuthCookie.HashOf(context.Request) is not { } hash)
        {
            return NotFound();
        }

        // Spec 0097, SR-02: the cookie names the request waiting in this browser now, which a later sign in started in
        // the same browser replaces. Approve only the request the page read.
        if (!OAuthSecrets.ConsentTagMatches(keyedHash, hash, body.RequestTag))
        {
            return OAuthErrors.Changed.Problem("The sign in request waiting in this browser is not the one this page showed.");
        }

        var lifetime = (int)(grant.ExpiresAt - now).TotalSeconds;
        string? redirectTo;
        OAuthClientId clientId;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = AgentTokenEndpoints.Raw(db, transaction);
            if (!await projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
            {
                return ProjectErrors.ProjectNotFound.Problem("The project is being deleted.");
            }

            var (request, refusal) = await LockPendingAsync(connection, raw, hash, now, cancellationToken).ConfigureAwait(false);
            if (refusal is not null)
            {
                return refusal;
            }

            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext({"ai.agent_tokens:" + projectId.Value}))", cancellationToken).ConfigureAwait(false);
            var limit = settings.AgentTokens.MaxLivePerProject;
            if (await db.AgentTokens.CountAsync(t => t.RevokedAt == null && t.ExpiresAt > now, cancellationToken).ConfigureAwait(false) >= limit)
            {
                return AiErrors.AgentTokenLimitReached.Problem($"The project already holds {limit} live agent tokens, the most this instance allows.",
                    $"Revoke tokens you no longer use. A project holds at most {limit} live agent tokens.");
            }

            var client = await OAuthClients.GetAsync(connection, raw, request!.ClientId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("A sign in request outlived its client.");
            clientId = client.Id;
            await OAuthRequestStore.DecideAsync(connection, raw, hash, OAuthRequestStatuses.Approved, approver, now, cancellationToken).ConfigureAwait(false);
            var (code, codeHash) = OAuthSecrets.New();
            await OAuthCodes.InsertAsync(connection, raw, new OAuthCode(codeHash, projectId, organizationId, client.Id, request.RedirectUri, request.CodeChallenge,
                request.Resource, grant.Name, grant.Scopes, lifetime, grant.DryRunOnly, approver, now, now + settings.OAuth.CodeLifetime, null, null),
                cancellationToken).ConfigureAwait(false);
            await outbox.WriteAsync(connection, raw, AgentAuthorizationApproved.Definition, organizationId, projectId, null,
                new AgentAuthorizationApproved(client.Id, client.Name, request.RedirectUri, projectId, grant.Name, grant.Scopes, grant.DryRunOnly, lifetime),
                now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, raw, new AuditEntry(AgentAuthorizationApproved.EventType, "oauth_client", client.Id.ToString(),
                AuditDiff.Of(null, [("client_name", client.Name), ("redirect_uri", request.RedirectUri), ("name", grant.Name), ("scopes", grant.Scopes),
                    ("dry_run_only", grant.DryRunOnly), ("expires_in_seconds", lifetime)]),
                organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            codes.Remember(codeHash);
            redirectTo = RedirectUris.Append(request.RedirectUri, [("code", code), ("state", request.State), ("iss", publicUrl.Origin)]);
        }

        if (dryRun.Active)
        {
            return TypedResults.Ok(new AgentAuthorizationDecisionBody(OAuthRequestStatuses.Approved, null));
        }

        AgentAuthCookie.Clear(context.Response);
        metrics.OAuthAuthorization("approved");
        LogApproved(logger, clientId, projectId);
        return TypedResults.Ok(new AgentAuthorizationDecisionBody(OAuthRequestStatuses.Approved, redirectTo));
    }

    private static async Task<Results<Ok<AgentAuthorizationDecisionBody>, ProblemResult>> DenyAsync(
        HttpContext context,
        AiDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IDryRunContext dryRun,
        PublicUrl publicUrl,
        IOptionsMonitor<AiOptions> options,
        AiMetrics metrics,
        TimeProvider time,
        ILogger<AgentAuthorizationLog> logger,
        CancellationToken cancellationToken)
    {
        if (!OAuthEndpoints.IsEnabled(options.CurrentValue))
        {
            return RouteNotFound(context);
        }

        if (tenant.Actor is not { Type: ActorType.Account, Id: { } accountId })
        {
            return PlatformErrors.AuthForbidden.Problem("Only a person may deny a sign in.");
        }

        if (AgentAuthCookie.HashOf(context.Request) is not { } hash)
        {
            return NotFound();
        }

        var now = time.GetUtcNow();
        string redirectTo;
        OAuthClientId clientId;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = AgentTokenEndpoints.Raw(db, transaction);
            var (request, refusal) = await LockPendingAsync(connection, raw, hash, now, cancellationToken).ConfigureAwait(false);
            if (refusal is not null)
            {
                return refusal;
            }

            var client = await OAuthClients.GetAsync(connection, raw, request!.ClientId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("A sign in request outlived its client.");
            clientId = client.Id;
            await OAuthRequestStore.DecideAsync(connection, raw, hash, OAuthRequestStatuses.Denied, AccountId.From(accountId), now, cancellationToken).ConfigureAwait(false);

            // No project: project scoped consumers (webhooks, realtime) never see a denial.
            await outbox.WriteAsync(connection, raw, AgentAuthorizationDenied.Definition, tenant.OrganizationId, null, null,
                new AgentAuthorizationDenied(client.Id, client.Name, request.RedirectUri), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, raw, new AuditEntry(AgentAuthorizationDenied.EventType, "oauth_client", client.Id.ToString(),
                AuditDiff.Of(null, [("client_name", client.Name), ("redirect_uri", request.RedirectUri)]), tenant.OrganizationId, null, now),
                cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            redirectTo = RedirectUris.Append(request.RedirectUri,
                [("error", "access_denied"), ("error_description", "The person denied access."), ("state", request.State), ("iss", publicUrl.Origin)]);
        }

        if (dryRun.Active)
        {
            return TypedResults.Ok(new AgentAuthorizationDecisionBody(OAuthRequestStatuses.Denied, null));
        }

        AgentAuthCookie.Clear(context.Response);
        metrics.OAuthAuthorization("denied");
        LogDenied(logger, clientId);
        return TypedResults.Ok(new AgentAuthorizationDecisionBody(OAuthRequestStatuses.Denied, redirectTo));
    }

    // Locks the cookie's request: missing or expired 404, decided 409.
    private static async Task<(OAuthRequest? Request, ProblemResult? Refusal)> LockPendingAsync(NpgsqlConnection connection, NpgsqlTransaction raw, byte[] hash,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var request = await OAuthRequestStore.FindAsync(connection, raw, hash, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (request is null || request.ExpiresAt <= now)
        {
            return (null, NotFound());
        }

        return request.Status == OAuthRequestStatuses.Pending
            ? (request, null)
            : (null, OAuthErrors.Decided.Problem($"This sign in request was {request.Status} already."));
    }

    private static string AsciiUrl(string url)
    {
        var uri = new Uri(url);
        return uri.Host == uri.IdnHost ? url : url.Replace(uri.Host, uri.IdnHost, StringComparison.OrdinalIgnoreCase);
    }

    private static ProblemResult NotFound() =>
        OAuthErrors.NotFound.Problem("No sign in request is waiting in this browser.");

    private static ProblemResult RouteNotFound(HttpContext context) =>
        PlatformErrors.RouteNotFound.Problem($"No route matches {context.Request.Method} {context.Request.Path}.");

    [LoggerMessage(Level = LogLevel.Information, Message = "Approved an OAuth sign in of the client {OAuthClientId} in the project {ProjectId}")]
    private static partial void LogApproved(ILogger logger, OAuthClientId oAuthClientId, ProjectId projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Denied an OAuth sign in of the client {OAuthClientId}")]
    private static partial void LogDenied(ILogger logger, OAuthClientId oAuthClientId);
}

/// <summary>The log category of the consent operations.</summary>
internal sealed class AgentAuthorizationLog;
