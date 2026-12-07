using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions.Identify;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Auth.UserSessions;

/// <summary>
/// The end user session operations (spec 0016, "API surface"), tagged <c>client</c>: read, end and end everywhere with
/// the user's access token, and the anonymous refresh with the refresh token.
/// </summary>
internal static class UserSessionEndpoints
{
    public static void Map(RouteGroupBuilder auth)
    {
        auth.MapGet("/session", GetAsync)
            .RequiresNoScope()
            .RequiresProject()
            .WithName("auth.get_session")
            .WithSummary("Get the signed in user's current session and the user. Needs the user's access token.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound);

        auth.MapDelete("/session", EndAsync)
            .RequiresNoScope()
            .RequiresProject()
            .WithName("auth.end_session")
            .WithSummary("Sign out on this device: ends the session of this access token. Its access and refresh tokens stop working at once.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound);

        auth.MapDelete("/sessions", EndAllAsync)
            .RequiresNoScope()
            .RequiresProject()
            .WithName("auth.end_sessions")
            .WithSummary("Sign out everywhere: ends every session of the signed in user in this project.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound);

        auth.MapPost("/sessions/refresh", RefreshAsync)
            .AllowAnonymous()
            .RequiresProject()
            .WithSecretResponse()
            .IgnoresIdempotencyKey()
            .WithName("auth.refresh_session")
            .WithSummary("Swap the session's refresh token for a new access token and a new refresh token. A refresh token works once; keep the newest.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AuthErrors.RefreshTokenInvalid, AuthErrors.RefreshTokenReused,
                CredentialErrors.SessionEnded, CredentialErrors.TokenLookupsLimited);

        auth.MapGet("/projects/{project_id}/jwks", JwksEndpoint.GetAsync)
            .AllowAnonymous()
            .WithName("auth.get_jwks")
            .WithSummary("Get the project's public signing keys as a JWKS, to verify its access tokens in your own backend. Cache it for 5 minutes and fetch it again on an unknown kid.")
            .WithErrors(ProjectErrors.ProjectNotFound);
    }

    private static async Task<Results<Ok<CurrentUserSessionBody>, ProblemResult>> GetAsync(
        HttpContext context,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IOptions<AuthOptions> options,
        CancellationToken cancellationToken)
    {
        if (context.Features.Get<UserCaller>() is not { } caller)
        {
            return OnlyUsers();
        }

        var (projectId, _) = UserEndpoints.Tenant(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var session = await UserSessionRows.ReadSessionAsync(connection, transaction, caller.SessionId, forUpdate: false, cancellationToken).ConfigureAwait(false);
        var user = await UserSessionRows.ReadUserAsync(connection, transaction, caller.UserId, forUpdate: false, cancellationToken).ConfigureAwait(false);
        if (user is not null)
        {
            await OAuth.UserIdentityStore.LoadAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (session is null || user is null)
        {
            return CredentialErrors.SessionEnded.Problem("This access token's session has ended. Sign in again.");
        }

        return TypedResults.Ok(new CurrentUserSessionBody(UserSessionBody.From(session, options.Value.UserSessions.IdleTimeout), UserBody.From(user)));
    }

    private static async Task<Results<NoContent, ProblemResult>> EndAsync(HttpContext context, ITenantContext tenant, SessionEnder ender, CancellationToken cancellationToken)
    {
        if (context.Features.Get<UserCaller>() is not { } caller)
        {
            return OnlyUsers();
        }

        var (projectId, organizationId) = UserEndpoints.Tenant(tenant);
        await ender.EndOneAsync(projectId, organizationId, caller.SessionId, caller.UserId, EndReasons.SignedOut, cancellationToken).ConfigureAwait(false);
        return ApiResults.NoContent();
    }

    private static async Task<Results<NoContent, ProblemResult>> EndAllAsync(HttpContext context, ITenantContext tenant, SessionEnder ender, CancellationToken cancellationToken)
    {
        if (context.Features.Get<UserCaller>() is not { } caller)
        {
            return OnlyUsers();
        }

        var (projectId, organizationId) = UserEndpoints.Tenant(tenant);
        var problem = await ender.EndAllAsync(projectId, organizationId, caller.UserId, EndReasons.SignedOutEverywhere, requireUser: false, cancellationToken).ConfigureAwait(false);
        return problem is null ? ApiResults.NoContent() : problem;
    }

    private static async Task<Results<Ok<UserTokensBody>, ProblemResult>> RefreshAsync(
        RefreshSessionRequest request,
        HttpContext context,
        TenantContextHolder tenant,
        SessionRefresher refresher,
        CancellationToken cancellationToken)
    {
        // The project stage resolved Orvano-Project for this anonymous call; a request that also carried a credential has none.
        if (tenant.IsSet || context.Features.Get<AnonymousProject>() is not { } project)
        {
            return PlatformErrors.AuthForbidden.Problem("A refresh carries no other credential: the refresh token in the body is the credential.");
        }

        var refreshed = await refresher.RefreshAsync(project, request.RefreshToken, tenant, tenant.ClientIp, cancellationToken).ConfigureAwait(false);
        return refreshed.Problem is { } problem ? problem : TypedResults.Ok(refreshed.Tokens!);
    }

    private static ProblemResult OnlyUsers() => PlatformErrors.AuthForbidden.Problem("Only a signed in user may call this.");
}
