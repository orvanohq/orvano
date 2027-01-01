using System.Globalization;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Projects.ApiKeys.Identify;

/// <summary>The answer of <see cref="ApiKeyCheck"/>: the live key, or the refusal the stage records.</summary>
internal sealed record ApiKeyOutcome(FoundApiKey? Key, ErrorDefinition? Error, string? Detail, IReadOnlyDictionary<string, string>? Headers);

/// <summary>
/// The checks of a server key (spec 0013, "Key identify"), shared by <see cref="ApiKeyIdentifyStage"/> and the realtime
/// credential check (spec 0042): the shape, then the limiter, then one lookup, then revoked and expired. Unknown
/// secrets count on <see cref="RejectionLimiter.ApiKeys"/>; a database failure throws <c>service.unavailable</c>.
/// </summary>
internal sealed partial class ApiKeyCheck(
    ApiKeyLookup lookup,
    [FromKeyedServices(RejectionLimiter.ApiKeys)] RejectionLimiter limiter,
    ProjectsMetrics metrics,
    TimeProvider time,
    ILogger<ApiKeyCheck> logger)
{
    public async Task<ApiKeyOutcome> CheckAsync(string token, IPAddress? clientIp, CancellationToken cancellationToken)
    {
        if (!ApiKeySecret.TryParse(token, out var secret))
        {
            // A wrong form costs no database read, and the limiter neither checks nor counts it.
            return Reject(CredentialErrors.ApiKeyInvalid, "The Authorization header holds no valid Orvano server key.", "invalid");
        }

        if (!limiter.Allows(clientIp, secret.Hash))
        {
            return Reject(CredentialErrors.ApiKeyLookupsLimited, "Too many unknown API keys from this address. Wait and try again.", "limited",
                new Dictionary<string, string> { [ApiHeaders.RetryAfter] = limiter.SecondsToWindowEnd().ToString(CultureInfo.InvariantCulture) });
        }

        FoundApiKey? key;
        try
        {
            key = await lookup.FindAsync(secret.Hash, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (DatabaseFailures.IsTransient(exception))
        {
            var level = DatabaseFailures.LevelOf(exception);
            LogLookupFailed(logger, level, exception);
            throw new ApiException(PlatformErrors.ServiceUnavailable, "The API key could not be checked.",
                headers: new Dictionary<string, string> { [ApiHeaders.RetryAfter] = "5" });
        }

        if (key is null)
        {
            limiter.Rejected(clientIp, secret.Hash);
            return Reject(CredentialErrors.ApiKeyInvalid, "No key of this server has this secret.", "invalid");
        }

        var status = ApiKeyStatuses.Of(key.RevokedAt, key.ExpiresAt, time.GetUtcNow());
        if (status is ApiKeyStatus.Revoked or ApiKeyStatus.Expired)
        {
            limiter.Forget(secret.Hash);
        }
        else
        {
            limiter.Remember(secret.Hash);
        }

        return status switch
        {
            ApiKeyStatus.Revoked => Reject(CredentialErrors.ApiKeyRevoked, $"The API key {key.Id} was revoked.", "revoked"),
            ApiKeyStatus.Expired => Reject(CredentialErrors.ApiKeyExpired,
                $"The API key {key.Id} expired at {key.ExpiresAt!.Value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}.", "expired"),
            _ => new ApiKeyOutcome(key, null, null, null),
        };
    }

    private ApiKeyOutcome Reject(ErrorDefinition error, string detail, string reason, IReadOnlyDictionary<string, string>? headers = null)
    {
        metrics.ApiKeyRejected(reason);
        return new ApiKeyOutcome(null, error, detail, headers);
    }

    [LoggerMessage(Message = "An API key could not be checked; answering service.unavailable")]
    private static partial void LogLookupFailed(ILogger logger, LogLevel level, Exception exception);
}
