using System.Globalization;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.UserSessions.Tokens;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.UserSessions.Identify;

/// <summary>An access token that passed every check, with what its caller needs.</summary>
/// <param name="Claims">The token's claims.</param>
/// <param name="Project">The token's project.</param>
/// <param name="Labels">The user's labels as stored now (spec 0027).</param>
/// <param name="ExpiresAt">
/// When the token stops being valid with no event (spec 0042): the earliest of its <c>exp</c>, its key's
/// <c>retires_at</c>, the session's <c>expires_at</c> and its idle limit.
/// </param>
internal sealed record CheckedAccessToken(AccessTokenClaims Claims, ProjectSummary Project, IReadOnlyList<string> Labels, DateTimeOffset ExpiresAt);

/// <summary>The answer of <see cref="AccessTokenCheck"/>: the token, or the refusal the stage records.</summary>
internal sealed record AccessTokenOutcome(CheckedAccessToken? Token, ErrorDefinition? Error, string? Detail, IReadOnlyDictionary<string, string>? Headers)
{
    public static AccessTokenOutcome Refused(ErrorDefinition error, string detail, IReadOnlyDictionary<string, string>? headers = null) => new(null, error, detail, headers);
}

/// <summary>
/// The checks of an end user access token (spec 0016, "User token identify"), shared by <see cref="UserTokenIdentifyStage"/>
/// and the realtime credential check (spec 0042): cheapest first, the shape, then <c>exp</c>, then the cached key, then
/// the limiter, then one read. A refusal counts on <see cref="RejectionLimiter.UserTokens"/> as before; a database
/// failure throws <c>service.unavailable</c>.
/// </summary>
internal sealed partial class AccessTokenCheck(
    UserSessionLookup lookup,
    PublicKeyCache publicKeys,
    IProjectDirectory projects,
    [FromKeyedServices(RejectionLimiter.UserTokens)] RejectionLimiter limiter,
    IOptions<AuthOptions> options,
    AuthMetrics metrics,
    TimeProvider time,
    ILogger<AccessTokenCheck> logger)
{
    public async Task<AccessTokenOutcome> CheckAsync(string token, IPAddress? clientIp, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (!AccessTokenReader.TryParse(token, now, out var claims))
        {
            // A wrong form costs no database read, and the limiter neither checks nor counts it.
            return Reject(CredentialErrors.TokenInvalid, "The Authorization header holds no valid Orvano access token.", "malformed");
        }

        if (claims.ExpiresAt <= now)
        {
            return Reject(CredentialErrors.TokenExpired,
                $"This access token expired at {claims.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}. Refresh the session.", "expired");
        }

        var verified = false;
        if (publicKeys.Find(claims.KeyId) is { } cached)
        {
            // A known key needs no read to judge the signature, so a good token skips the limiter.
            if (!await AccessTokenReader.VerifyAsync(claims, cached, now).ConfigureAwait(false))
            {
                limiter.Rejected(clientIp);
                return Reject(CredentialErrors.TokenInvalid, "The access token's signature does not verify.", "invalid");
            }

            verified = true;
        }
        else if (!limiter.Allows(clientIp, LimiterKeyOf(claims.ProjectId, claims.KeyId)))
        {
            return Reject(CredentialErrors.TokenLookupsLimited, "Too many unknown tokens from this address. Wait and try again.", "limited",
                new Dictionary<string, string> { [ApiHeaders.RetryAfter] = limiter.SecondsToWindowEnd().ToString(CultureInfo.InvariantCulture) });
        }

        AccessTokenRows rows;
        ProjectSummary? project;
        try
        {
            rows = await lookup.ReadForTokenAsync(claims.ProjectId, claims.KeyId, claims.SessionId, cancellationToken).ConfigureAwait(false);
            project = await projects.FindAsync(claims.ProjectId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IdentifyStage.IsDatabaseFailure(exception))
        {
            var level = DatabaseFailures.LevelOf(exception);
            LogLookupFailed(logger, level, exception);
            throw new ApiException(PlatformErrors.ServiceUnavailable, "The access token could not be checked.",
                headers: new Dictionary<string, string> { [ApiHeaders.RetryAfter] = "5" });
        }

        // The row decides which key may verify: a key that is gone or retired refuses the token whatever the cache holds.
        if (rows.PublicJwk is null || (rows.KeyRetiresAt is { } retires && retires <= now))
        {
            limiter.Rejected(clientIp, LimiterKeyOf(claims.ProjectId, claims.KeyId));
            return Reject(CredentialErrors.TokenInvalid, "The signing key this access token names is unknown or retired.", "invalid");
        }

        if (!verified)
        {
            var key = publicKeys.Add(claims.KeyId, claims.ProjectId, rows.PublicJwk);
            if (key is null || !await AccessTokenReader.VerifyAsync(claims, key, now).ConfigureAwait(false))
            {
                limiter.Rejected(clientIp);
                return Reject(CredentialErrors.TokenInvalid, "The access token's signature does not verify.", "invalid");
            }
        }

        var idle = options.Value.UserSessions.IdleTimeout;
        if (rows.SessionUserId != claims.UserId || UserSession.IsExpired(rows.LastRefreshedAt, rows.ExpiresAt, now, idle) || project is null)
        {
            return Reject(CredentialErrors.SessionEnded, "This access token's session has ended. Sign in again.", "session_ended");
        }

        var expiresAt = Earliest(claims.ExpiresAt, rows.KeyRetiresAt, rows.ExpiresAt, rows.LastRefreshedAt + idle);
        return new AccessTokenOutcome(new CheckedAccessToken(claims, project, rows.Labels, expiresAt), null, null, null);
    }

    /// <summary>
    /// What the limiter remembers of a signing key this process signed with (spec 0101, AC-1): one read then caches the key,
    /// and a cached key needs no read to refuse a forged token. With its project, so a token that names the key under another
    /// project never makes the limiter forget it.
    /// </summary>
    internal static byte[] LimiterKeyOf(ProjectId project, SigningKeyId kid) => System.Text.Encoding.UTF8.GetBytes($"{project}/{kid}");

    private static DateTimeOffset Earliest(DateTimeOffset first, params DateTimeOffset?[] others)
    {
        var earliest = first;
        foreach (var other in others)
        {
            if (other is { } at && at < earliest)
            {
                earliest = at;
            }
        }

        return earliest;
    }

    private AccessTokenOutcome Reject(ErrorDefinition error, string detail, string reason, IReadOnlyDictionary<string, string>? headers = null)
    {
        metrics.UserTokenRejected(reason);
        return AccessTokenOutcome.Refused(error, detail, headers);
    }

    [LoggerMessage(Message = "An access token could not be checked; answering service.unavailable")]
    private static partial void LogLookupFailed(ILogger logger, LogLevel level, Exception exception);
}
