using System.Data;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Ai.AgentTokens;
using Orvano.Modules.Ai.AgentTokens.Ending;
using Orvano.Modules.Ai.Persistence;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>
/// <c>POST /oauth/token</c> (spec 0063, AC-14 to AC-17): swaps a live, single use, PKCE bound code for an ordinary
/// agent token issued through <see cref="AgentToken.Issue"/> with the approver as issuer. The checks run in the AC-15
/// order; every refusal from the expiry check on marks the code used and commits first, and a used code revokes the
/// token its first exchange issued (AC-16).
/// </summary>
internal static partial class TokenEndpoint
{
    public const int MaxBodyBytes = 8 * 1024;

    private static readonly string[] Required = ["grant_type", "code", "client_id", "code_verifier"];

    public static async Task HandleAsync(HttpContext context, NpgsqlDataSource database, AiDbContext db, IProjectDirectory projects, IMembershipDirectory memberships,
        IOutboxWriter outbox, IAuditWriter audit, TenantContextHolder tenant,
        [FromKeyedServices(RejectionLimiter.OAuthCodes)] RejectionLimiter misses, IOptionsMonitor<AiOptions> options, AiMetrics metrics, TimeProvider time,
        ILogger<TokenEndpointLog> logger)
    {
        if (!await OAuthEndpoints.StartAsync(context, cors: true).ConfigureAwait(false))
        {
            return;
        }

        OAuthJson.NoStore(context.Response);
        try
        {
            var exchange = new Exchange(context, database, db, projects, memberships, outbox, audit, tenant, misses, options.CurrentValue, metrics, time, logger);
            await exchange.RunAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (OAuthEndpoints.IsOutage(exception))
        {
            await OAuthEndpoints.OutageAsync(context).ConfigureAwait(false);
        }
    }

    private sealed class Exchange(HttpContext context, NpgsqlDataSource database, AiDbContext db, IProjectDirectory projects, IMembershipDirectory memberships,
        IOutboxWriter outbox, IAuditWriter audit, TenantContextHolder tenant, RejectionLimiter misses, AiOptions options,
        AiMetrics metrics, TimeProvider time, ILogger logger)
    {
        private CancellationToken Aborted => context.RequestAborted;

        public async Task RunAsync()
        {
            // (1) HTTPS.
            if (!HttpsGuard.Allows(context.Request))
            {
                await InvalidRequestAsync("HTTPS is required.").ConfigureAwait(false);
                return;
            }

            // (2) The form: the cap, no repeats, the four required parameters and the verifier's form.
            var form = await ReadFormAsync().ConfigureAwait(false);
            if (form is null)
            {
                await InvalidRequestAsync("Send an application/x-www-form-urlencoded body of at most 8 KiB, each parameter once.").ConfigureAwait(false);
                return;
            }

            string? Get(string name) => form.TryGetValue(name, out var value) ? value.ToString() : null;
            if (Required.FirstOrDefault(name => string.IsNullOrEmpty(Get(name))) is { } missing)
            {
                await InvalidRequestAsync($"The parameter {missing} is required.").ConfigureAwait(false);
                return;
            }

            if (!OAuthSecrets.IsPkceValue(Get("code_verifier")))
            {
                await InvalidRequestAsync("code_verifier must be 43 to 128 characters of A-Z, a-z, 0-9, '-', '.', '_' and '~'.").ConfigureAwait(false);
                return;
            }

            // (3) The grant.
            if (Get("grant_type") != "authorization_code")
            {
                metrics.OAuthToken("invalid_grant");
                await OAuthJson.ErrorAsync(context, StatusCodes.Status400BadRequest, "unsupported_grant_type", "Only grant_type=authorization_code is supported.").ConfigureAwait(false);
                return;
            }

            // (4) A public client: no Basic credentials and no secret. Another Authorization scheme is ignored.
            var authorization = context.Request.Headers.Authorization.ToString();
            if (authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(Get("client_secret")))
            {
                await InvalidClientAsync("This server has only public clients: send no client secret.").ConfigureAwait(false);
                return;
            }

            // (5) A known client.
            var client = await OAuthClients.FindAsync(database, Get("client_id")!, Aborted).ConfigureAwait(false);
            if (client is null)
            {
                await InvalidClientAsync("The client is not known.").ConfigureAwait(false);
                return;
            }

            // (6) The miss limiter, before any code lookup.
            var address = OAuthSecrets.LimitKey(context.Features.Get<RequestContextFeature>()?.ClientIp ?? context.Connection.RemoteIpAddress);
            var codeHash = OAuthSecrets.HashOf(Get("code"));
            if (!misses.Allows(address, codeHash))
            {
                metrics.OAuthToken("limited");
                await OAuthJson.ErrorAsync(context, StatusCodes.Status429TooManyRequests, "invalid_request", "Too many unknown codes from this address. Try again later.",
                    misses.SecondsToWindowEnd()).ConfigureAwait(false);
                return;
            }

            // (7) A code that matches a row.
            var where = codeHash is null ? null : await OAuthCodes.FindProjectAsync(database, codeHash, Aborted).ConfigureAwait(false);
            if (where is not { } found)
            {
                misses.Rejected(address, codeHash);
                await InvalidGrantAsync("The code is not valid.").ConfigureAwait(false);
                return;
            }

            await ExchangeAsync(client, codeHash!, found.ProjectId, Get("code_verifier")!, Get("redirect_uri"), Get("resource")).ConfigureAwait(false);
        }

        private async Task ExchangeAsync(OAuthClient client, byte[] codeHash, ProjectId projectId, string verifier, string? redirectUri, string? resource)
        {
            var now = time.GetUtcNow();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, Aborted).ConfigureAwait(false);
            var (connection, raw) = AgentTokenEndpoints.Raw(db, transaction);

            // (8) Hold the project, set its wall, lock the code.
            if (!await projects.HoldAsync(connection, raw, projectId, Aborted).ConfigureAwait(false))
            {
                await InvalidGrantAsync("The code's project no longer exists.").ConfigureAwait(false);
                return;
            }

            await AiSql.UseProjectAsync(connection, raw, projectId, Aborted).ConfigureAwait(false);
            if (await OAuthCodes.LockAsync(connection, raw, codeHash, Aborted).ConfigureAwait(false) is not { } code)
            {
                await InvalidGrantAsync("The code is not valid.").ConfigureAwait(false);
                return;
            }

            // (9) A used code: revoke what its first exchange issued (AC-16).
            if (code.UsedAt is not null)
            {
                await ReusedAsync(connection, raw, transaction, code, now).ConfigureAwait(false);
                return;
            }

            // (10) to (15): every refusal marks the code used and commits first.
            var refusal = await CheckAsync(code, client, verifier, redirectUri, resource, connection, raw, now).ConfigureAwait(false);
            if (refusal is { } refused)
            {
                await OAuthCodes.MarkUsedAsync(connection, raw, codeHash, null, now, Aborted).ConfigureAwait(false);
                await transaction.CommitAsync(Aborted).ConfigureAwait(false);
                metrics.OAuthToken("invalid_grant");
                await OAuthJson.ErrorAsync(context, StatusCodes.Status400BadRequest, refused.Error, refused.Description).ConfigureAwait(false);
                return;
            }

            var settings = options.AgentTokens;
            var secret = AgentTokenSecret.Generate();
            var (token, errors) = AgentToken.Issue(code.ProjectId, code.OrganizationId, code.Name, [.. code.Scopes], code.LifetimeSeconds, code.DryRunOnly,
                code.IssuedBy, secret, settings.DefaultLifetime, settings.MaxLifetime, now, code.ClientId, code.DecidedAt);
            if (token is null)
            {
                // The rules were checked at approve; a setting changed since (a shorter maximum is caught above).
                await OAuthCodes.MarkUsedAsync(connection, raw, codeHash, null, now, Aborted).ConfigureAwait(false);
                await transaction.CommitAsync(Aborted).ConfigureAwait(false);
                await InvalidGrantAsync("The grant no longer fits this server's agent token rules: " + errors[0].Reason).ConfigureAwait(false);
                return;
            }

            tenant.Set(new Actor(ActorType.Account, code.IssuedBy.Value, null), code.OrganizationId, code.ProjectId);
            db.AgentTokens.Add(token);
            await db.SaveChangesAsync(Aborted).ConfigureAwait(false);
            await OAuthCodes.MarkUsedAsync(connection, raw, codeHash, token.Id, now, Aborted).ConfigureAwait(false);
            await OAuthClients.TouchAsync(connection, raw, client.Id, now, Aborted).ConfigureAwait(false);
            await outbox.WriteAsync(connection, raw, AgentTokenCreated.Definition, code.OrganizationId, code.ProjectId, null,
                new AgentTokenCreated(token.Id, code.ProjectId, token.Name, token.Scopes, token.DryRunOnly, token.ExpiresAt, token.IssuedBy, client.Id), now, Aborted)
                .ConfigureAwait(false);
            await audit.WriteAsync(connection, raw, AgentTokenEndpoints.CreatedAudit(token, now), Aborted).ConfigureAwait(false);
            await transaction.CommitAsync(Aborted).ConfigureAwait(false);

            metrics.Created();
            metrics.OAuthToken("issued");
            LogIssued(logger, client.Id, code.ProjectId, token.Id);
            context.Response.Headers[HeaderNames.Pragma] = "no-cache";
            await OAuthJson.WriteAsync(context, StatusCodes.Status200OK,
                new TokenBody(secret.Reveal(), "Bearer", (long)(token.ExpiresAt - now).TotalSeconds, string.Join(' ', token.Scopes)),
                OAuthJsonContext.Default.TokenBody).ConfigureAwait(false);
        }

        // AC-15 steps 10 to 14, then AC-17.
        private async Task<(string Error, string Description)?> CheckAsync(OAuthCode code, OAuthClient client, string verifier, string? redirectUri, string? resource,
            NpgsqlConnection connection, NpgsqlTransaction raw, DateTimeOffset now)
        {
            if (code.ExpiresAt <= now)
            {
                return ("invalid_grant", "The code expired. Sign in again.");
            }

            if (code.ClientId != client.Id)
            {
                return ("invalid_grant", "The code was issued to another client.");
            }

            if (redirectUri is not null && !string.Equals(redirectUri, code.RedirectUri, StringComparison.Ordinal))
            {
                return ("invalid_grant", "redirect_uri does not match the one the sign in used.");
            }

            if (!OAuthSecrets.VerifierMatches(verifier, code.CodeChallenge))
            {
                return ("invalid_grant", "code_verifier does not match the code challenge.");
            }

            if (resource is not null && !AuthorizeEndpoint.ResourceMatches(resource, code.Resource[..^Orvano.Infrastructure.Api.ApiPaths.Mcp.Length]))
            {
                return ("invalid_target", "resource does not match the one the sign in asked for.");
            }

            // AC-17: the approver still a developer or admin of the project's organization, the project under its token
            // limit, the lifetime within today's maximum.
            var membership = await memberships.FindByAccountAsync(code.IssuedBy, Aborted).ConfigureAwait(false);
            if (membership is null || membership.OrganizationId != code.OrganizationId || !ApiRoles.TryParse(membership.Role, out var role) || role < ApiRole.Developer)
            {
                return ("invalid_grant", "The person who approved this sign in may no longer issue agent tokens.");
            }

            if (TimeSpan.FromSeconds(code.LifetimeSeconds) > options.AgentTokens.MaxLifetime)
            {
                return ("invalid_grant", "The approved lifetime is longer than this server now allows. Sign in again.");
            }

            await using (var @lock = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtext($1))", connection, raw))
            {
                @lock.Parameters.AddWithValue("ai.agent_tokens:" + code.ProjectId.Value);
                await @lock.ExecuteNonQueryAsync(Aborted).ConfigureAwait(false);
            }

            var limit = options.AgentTokens.MaxLivePerProject;
            if (await db.AgentTokens.CountAsync(t => t.RevokedAt == null && t.ExpiresAt > now, Aborted).ConfigureAwait(false) >= limit)
            {
                return ("invalid_grant", "The project holds the most live agent tokens this server allows.");
            }

            return null;
        }

        private async Task ReusedAsync(NpgsqlConnection connection, NpgsqlTransaction raw, IDbContextTransaction transaction, OAuthCode code, DateTimeOffset now)
        {
            tenant.Set(Actor.System, code.OrganizationId, code.ProjectId);
            if (code.AgentTokenId is { } tokenId)
            {
                var rows = await db.AgentTokens.FromSql($"SELECT * FROM ai.agent_tokens WHERE id = {tokenId.Value} FOR NO KEY UPDATE")
                    .ToListAsync(Aborted).ConfigureAwait(false);
                if (rows is [var token] && token.Revoke(AgentTokenRevokeReasons.OAuthCodeReused, now))
                {
                    await db.SaveChangesAsync(Aborted).ConfigureAwait(false);
                    await AgentTokenEndpoints.WriteRevokedAsync(outbox, audit, connection, raw, token, code.OrganizationId, now, Aborted).ConfigureAwait(false);
                    metrics.Revoked(AgentTokenRevokeReasons.OAuthCodeReused);
                    LogReused(logger, code.ClientId, code.ProjectId, token.Id);
                }
            }

            await transaction.CommitAsync(Aborted).ConfigureAwait(false);
            metrics.OAuthToken("reused");
            await OAuthJson.ErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_grant", "The code was already used. Sign in again.").ConfigureAwait(false);
        }

        private Task InvalidRequestAsync(string description)
        {
            metrics.OAuthToken("invalid_grant");
            return OAuthJson.ErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_request", description);
        }

        private Task InvalidClientAsync(string description)
        {
            metrics.OAuthToken("invalid_client");
            return OAuthJson.ErrorAsync(context, StatusCodes.Status401Unauthorized, "invalid_client", description);
        }

        private Task InvalidGrantAsync(string description)
        {
            metrics.OAuthToken("invalid_grant");
            return OAuthJson.ErrorAsync(context, StatusCodes.Status400BadRequest, "invalid_grant", description);
        }

        // The body as form fields, or null when it is not the form, is over the cap or repeats a parameter.
        private async Task<Dictionary<string, Microsoft.Extensions.Primitives.StringValues>?> ReadFormAsync()
        {
            var type = context.Request.ContentType;
            if (type is null || !MediaTypeHeaderValue.TryParse(type, out var media)
                || !string.Equals(media.MediaType.Value, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var body = await OAuthBodies.ReadAsync(context, MaxBodyBytes).ConfigureAwait(false);
            if (body is null)
            {
                return null;
            }

            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(body);
            }
            catch (DecoderFallbackException)
            {
                return null;
            }

            var fields = QueryHelpers.ParseQuery(text);
            return fields.Values.Any(v => v.Count > 1) ? null : fields;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Issued the agent token {AgentTokenId} to the OAuth client {OAuthClientId} in the project {ProjectId}")]
    private static partial void LogIssued(ILogger logger, OAuthClientId oAuthClientId, ProjectId projectId, AgentTokenId agentTokenId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "An OAuth code of the client {OAuthClientId} was used twice; revoked the agent token {AgentTokenId} in the project {ProjectId}")]
    private static partial void LogReused(ILogger logger, OAuthClientId oAuthClientId, ProjectId projectId, AgentTokenId agentTokenId);
}

/// <summary>The log category of the OAuth token endpoint.</summary>
internal sealed class TokenEndpointLog;
