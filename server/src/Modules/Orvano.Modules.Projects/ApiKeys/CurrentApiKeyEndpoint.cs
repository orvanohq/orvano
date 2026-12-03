using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Projects.Persistence;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.ApiKeys;

/// <summary>
/// <c>GET /v1/api_key</c> (spec 0013, AC-14): the calling key itself. The first endpoint a key may call, so a backend
/// can check its key, its scopes and its expiry. Tagged <c>server</c>; any live key may call it.
/// </summary>
internal static class CurrentApiKeyEndpoint
{
    public static void Map(RouteGroupBuilder v1)
    {
        v1.MapGet("/api_key", GetAsync)
            .WithSurface(ApiSurface.Server)
            .RequiresNoScope()
            .RequiresProject()
            .WithName("api_key.get_current")
            .WithSummary("Get the API key this request is signed with: its name, scopes, project and expiry. Never its secret.")
            .WithErrors(ProjectsErrors.ProjectMismatch);
    }

    private static async Task<Results<Ok<ApiKeyBody>, ProblemResult>> GetAsync(
        ITenantContext tenant,
        ProjectsDbContext db,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (tenant.Actor is not { Type: ActorType.ApiKey, Id: { } id })
        {
            return PlatformErrors.AuthForbidden.Problem("Only an API key may call this.");
        }

        var apiKeyId = ApiKeyId.From(id);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var key = await db.ApiKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Id == apiKeyId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return key is null
            ? CredentialErrors.ApiKeyInvalid.Problem("No key of this server has this secret.")
            : TypedResults.Ok(ApiKeyBody.From(key, time.GetUtcNow()));
    }
}
