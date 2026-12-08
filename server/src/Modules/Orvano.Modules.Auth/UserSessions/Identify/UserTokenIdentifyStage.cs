using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.UserSessions.Tokens;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.UserSessions.Identify;

/// <summary>"This request runs as this end user, in this session", set on <c>HttpContext.Features</c> by the user token stage.</summary>
/// <param name="SessionId">The session, the token's <c>sid</c>.</param>
/// <param name="UserId">The user, the token's <c>sub</c>.</param>
internal sealed record UserCaller(UserSessionId SessionId, UserId UserId);

/// <summary>
/// The request's <see cref="IEndUserClaims"/> (spec 0027, AC-11), scoped to the request: set once by the user token
/// stage, <see langword="null"/> for every other caller.
/// </summary>
internal sealed class EndUserClaimsHolder : IEndUserClaims
{
    /// <inheritdoc />
    public EndUserClaims? Current { get; private set; }

    public void Set(EndUserClaims claims)
    {
        ArgumentNullException.ThrowIfNull(claims);
        if (Current is not null)
        {
            throw new InvalidOperationException("The end user claims are set once per request.");
        }

        Current = claims;
    }
}

/// <summary>
/// Stage 6, order 120, between the cookie stage and the key stage (spec 0016, "User token identify"): turns
/// <c>Authorization: Bearer &lt;access token&gt;</c> into a user caller of the token's project. It answers nothing
/// itself; a refused token leaves a <see cref="RejectedCredential"/> that <c>Authorize</c> answers after the rate limit
/// counted the request. A caller already set, an anonymous endpoint, and an <c>ork_</c>, <c>ora_</c> or <c>orl_</c> token pass
/// untouched. Checks run cheapest first: the shape, then <c>exp</c>, then the cached key, then the limiter, then one read.
/// </summary>
internal sealed partial class UserTokenIdentifyStage(
    RequestDelegate next,
    UserSessionLookup lookup,
    PublicKeyCache publicKeys,
    IProjectDirectory projects,
    [FromKeyedServices(RejectionLimiter.UserTokens)] RejectionLimiter limiter,
    IOptions<AuthOptions> options,
    AuthMetrics metrics,
    TimeProvider time,
    ILogger<UserTokenIdentifyStage> logger)
{
    private const string Bearer = "Bearer ";

    public async Task InvokeAsync(HttpContext context, TenantContextHolder tenant, EndUserClaimsHolder endUser)
    {
        if (ApiPaths.MatchedV1Endpoint(context) is not { } endpoint
            || tenant.IsSet
            || ReadToken(context.Request) is not { } token
            || endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var now = time.GetUtcNow();
        if (!AccessTokenReader.TryParse(token, now, out var claims))
        {
            // A wrong form costs no database read, and the limiter neither checks nor counts it.
            Reject(context, CredentialErrors.TokenInvalid, "The Authorization header holds no valid Orvano access token.", "malformed");
            await next(context).ConfigureAwait(false);
            return;
        }

        if (claims.ExpiresAt <= now)
        {
            Reject(context, CredentialErrors.TokenExpired,
                $"This access token expired at {claims.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}. Refresh the session.", "expired");
            await next(context).ConfigureAwait(false);
            return;
        }

        var clientIp = tenant.ClientIp;
        var verified = false;
        if (publicKeys.Find(claims.KeyId) is { } cached)
        {
            // A known key needs no read to judge the signature, so a good token skips the limiter.
            if (!await AccessTokenReader.VerifyAsync(claims, cached, now).ConfigureAwait(false))
            {
                limiter.Rejected(clientIp);
                Reject(context, CredentialErrors.TokenInvalid, "The access token's signature does not verify.", "invalid");
                await next(context).ConfigureAwait(false);
                return;
            }

            verified = true;
        }
        else if (!limiter.Allows(clientIp))
        {
            Reject(context, CredentialErrors.TokenLookupsLimited, "Too many unknown tokens from this address. Wait and try again.", "limited",
                new Dictionary<string, string> { [ApiHeaders.RetryAfter] = limiter.SecondsToWindowEnd().ToString(CultureInfo.InvariantCulture) });
            await next(context).ConfigureAwait(false);
            return;
        }

        AccessTokenRows rows;
        ProjectSummary? project;
        try
        {
            rows = await lookup.ReadForTokenAsync(claims.ProjectId, claims.KeyId, claims.SessionId, context.RequestAborted).ConfigureAwait(false);
            project = await projects.FindAsync(claims.ProjectId, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (IdentifyStage.IsDatabaseFailure(exception))
        {
            LogLookupFailed(logger, exception);
            throw new ApiException(PlatformErrors.ServiceUnavailable, "The access token could not be checked.",
                headers: new Dictionary<string, string> { [ApiHeaders.RetryAfter] = "5" });
        }

        // The row decides which key may verify: a key that is gone or retired refuses the token whatever the cache holds.
        if (rows.PublicJwk is null || (rows.KeyRetiresAt is { } retires && retires <= now))
        {
            limiter.Rejected(clientIp);
            Reject(context, CredentialErrors.TokenInvalid, "The signing key this access token names is unknown or retired.", "invalid");
            await next(context).ConfigureAwait(false);
            return;
        }

        if (!verified)
        {
            var key = publicKeys.Add(claims.KeyId, claims.ProjectId, rows.PublicJwk);
            if (key is null || !await AccessTokenReader.VerifyAsync(claims, key, now).ConfigureAwait(false))
            {
                limiter.Rejected(clientIp);
                Reject(context, CredentialErrors.TokenInvalid, "The access token's signature does not verify.", "invalid");
                await next(context).ConfigureAwait(false);
                return;
            }
        }

        var idle = options.Value.UserSessions.IdleTimeout;
        if (rows.SessionUserId != claims.UserId || UserSession.IsExpired(rows.LastRefreshedAt, rows.ExpiresAt, now, idle) || project is null)
        {
            Reject(context, CredentialErrors.SessionEnded, "This access token's session has ended. Sign in again.", "session_ended");
            await next(context).ConfigureAwait(false);
            return;
        }

        // Spec 0016: a user actor carries no name, so the append only audit log never holds an end user's email.
        tenant.Set(new Actor(ActorType.User, claims.UserId.Value, null), project.OrganizationId, claims.ProjectId);
        context.Features.Set(new UserCaller(claims.SessionId, claims.UserId));
        // Spec 0027: the labels come from the user row read with the session, never from the token's own claim.
        endUser.Set(new EndUserClaims(claims.UserId, claims.SessionId, rows.Labels));
        await next(context).ConfigureAwait(false);
    }

    /// <summary>
    /// The token of exactly one <c>Authorization</c> value of the form <c>Bearer &lt;token&gt;</c> (the scheme in any
    /// case), when it is not a server key (<c>ork_</c>), agent token (<c>ora_</c>) or CLI login token (<c>orl_</c>, spec 0031). Anything else belongs to other stages.
    /// </summary>
    internal static string? ReadToken(HttpRequest request)
    {
        if (request.Headers.Authorization is not { Count: 1 } values || values[0] is not { } value)
        {
            return null;
        }

        if (value.Length <= Bearer.Length || !value.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = value[Bearer.Length..];
        return token.Contains(' ', StringComparison.Ordinal)
            || token.StartsWith("ork_", StringComparison.Ordinal) || token.StartsWith("ora_", StringComparison.Ordinal) || token.StartsWith("orl_", StringComparison.Ordinal)
            ? null
            : token;
    }

    private void Reject(HttpContext context, ErrorDefinition error, string detail, string reason, IReadOnlyDictionary<string, string>? headers = null)
    {
        context.Features.Set(new RejectedCredential(error, detail, headers));
        metrics.UserTokenRejected(reason);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "An access token could not be checked; answering service.unavailable")]
    private static partial void LogLookupFailed(ILogger logger, Exception exception);
}
