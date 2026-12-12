using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Ai.Persistence;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.AgentTokens;

/// <summary>
/// <c>GET</c> and <c>DELETE /v1/agent_token</c> (spec 0033, AC-16): the calling agent token itself. Tagged <c>server</c>;
/// any live agent token may call them, and nobody else. The third agent operation, its own audit events, lives in
/// <c>Orvano.Infrastructure/Audit/</c>, the only place that reads the audit table.
/// </summary>
internal static class CurrentAgentTokenEndpoints
{
    private const string OnlyAgents = "Only an agent token may call this.";

    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/agent_token", GetAsync)
            .WithSurface(ApiSurface.Server)
            .RequiresNoScope()
            .RequiresProject()
            .WithName("agent_token.get_current")
            .WithSummary("Get the agent token this request is signed with: its name, scopes, project, issuer and expiry. Never the token itself.");

        v1.MapDelete("/agent_token", RevokeAsync)
            .WithSurface(ApiSurface.Server)
            .RequiresNoScope()
            .RequiresProject()
            .AgentSelfRevoke()
            .WithName("agent_token.revoke_current")
            .WithSummary("Revoke the agent token this request is signed with, when the agent is done. Its next request is refused.");
    }

    private static async Task<Results<Ok<CurrentAgentTokenBody>, ProblemResult>> GetAsync(
        ITenantContext tenant,
        AiDbContext db,
        NpgsqlDataSource database,
        IAccountDirectory accounts,
        IProjectDirectory projects,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (tenant.Actor is not { Type: ActorType.Agent, Id: { } id })
        {
            return PlatformErrors.AuthForbidden.Problem(OnlyAgents);
        }

        var tokenId = AgentTokenId.From(id);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var token = await db.AgentTokens.AsNoTracking().FirstOrDefaultAsync(t => t.Id == tokenId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (token is null)
        {
            return CredentialErrors.AgentTokenInvalid.Problem("No agent token of this server has this value.");
        }

        var issuer = await accounts.GetAsync(token.IssuedBy, cancellationToken).ConfigureAwait(false);
        var project = await projects.FindAsync(token.ProjectId, cancellationToken).ConfigureAwait(false);
        if (project is null)
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {token.ProjectId} no longer exists.");
        }

        var clients = await AgentTokenOAuthClientBody.ClientsAsync(database, [token], cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(CurrentAgentTokenBody.From(token, issuer?.Name, clients, new AgentTokenProjectBody(project.Id, project.Name), time.GetUtcNow()));
    }

    private static async Task<Results<NoContent, ProblemResult>> RevokeAsync(
        AiDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        IDryRunContext dryRun,
        AiMetrics metrics,
        TimeProvider time,
        ILogger<AgentTokenEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        if (tenant.Actor is not { Type: ActorType.Agent, Id: { } id })
        {
            return PlatformErrors.AuthForbidden.Problem(OnlyAgents);
        }

        var result = await AgentTokenEndpoints.RevokeOneAsync(AgentTokenId.From(id), AgentTokenRevokeReasons.Agent, db, tenant, outbox, audit, idempotency, dryRun,
            metrics, time, logger, cancellationToken).ConfigureAwait(false);
        return result.Result is ProblemResult
            ? CredentialErrors.AgentTokenInvalid.Problem("No agent token of this server has this value.")
            : result;
    }
}
