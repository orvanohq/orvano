using System.Globalization;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Ai.AgentTokens.Identify;

/// <summary>A live agent token whose issuer still holds a role in its organization.</summary>
internal sealed record CheckedAgentToken(FoundAgentToken Token, ApiRole IssuerRole);

/// <summary>The answer of <see cref="AgentTokenCheck"/>: the token, or the refusal the stage records.</summary>
internal sealed record AgentTokenOutcome(CheckedAgentToken? Token, ErrorDefinition? Error, string? Detail, IReadOnlyDictionary<string, string>? Headers);

/// <summary>
/// The checks of an agent token (spec 0033, "Agent identify"), shared by <see cref="AgentTokenIdentifyStage"/> and the
/// realtime credential check (spec 0042): the shape, the limiter, one lookup with the issuer's membership, then
/// revoked, expired and an issuer who left. Unknown tokens count on <see cref="RejectionLimiter.AgentTokens"/>; a
/// database failure throws <c>service.unavailable</c>.
/// </summary>
internal sealed partial class AgentTokenCheck(
    AgentTokenLookup lookup,
    IMembershipDirectory members,
    [FromKeyedServices(RejectionLimiter.AgentTokens)] RejectionLimiter limiter,
    AiMetrics metrics,
    TimeProvider time,
    ILogger<AgentTokenCheck> logger)
{
    public async Task<AgentTokenOutcome> CheckAsync(string token, IPAddress? clientIp, CancellationToken cancellationToken)
    {
        if (!AgentTokenSecret.TryParse(token, out var secret))
        {
            // A wrong form costs no database read, and the limiter neither checks nor counts it.
            return Reject(CredentialErrors.AgentTokenInvalid, "The Authorization header holds no valid Orvano agent token.", "invalid");
        }

        if (!limiter.Allows(clientIp, secret.Hash))
        {
            return Reject(CredentialErrors.AgentTokenLookupsLimited, "Too many unknown agent tokens from this address. Wait and try again.", "limited",
                new Dictionary<string, string> { [ApiHeaders.RetryAfter] = limiter.SecondsToWindowEnd().ToString(CultureInfo.InvariantCulture) });
        }

        var now = time.GetUtcNow();
        FoundAgentToken? found;
        AccountMembership? membership = null;
        try
        {
            found = await lookup.FindAsync(secret.Hash, cancellationToken).ConfigureAwait(false);
            if (found is not null && AgentTokenStatuses.Of(found.RevokedAt, found.ExpiresAt, now) == AgentTokenStatus.Live)
            {
                membership = await members.FindByAccountAsync(found.IssuedBy, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (DatabaseFailures.IsTransient(exception))
        {
            var level = DatabaseFailures.LevelOf(exception);
            LogLookupFailed(logger, level, exception);
            throw new ApiException(PlatformErrors.ServiceUnavailable, "The agent token could not be checked.",
                headers: new Dictionary<string, string> { [ApiHeaders.RetryAfter] = "5" });
        }

        if (found is null)
        {
            limiter.Rejected(clientIp, secret.Hash);
            return Reject(CredentialErrors.AgentTokenInvalid, "No agent token of this server has this value.", "invalid");
        }

        switch (AgentTokenStatuses.Of(found.RevokedAt, found.ExpiresAt, now))
        {
            case AgentTokenStatus.Revoked:
                limiter.Forget(secret.Hash);
                return Reject(CredentialErrors.AgentTokenRevoked, $"The agent token {found.Id} was revoked.", "revoked");
            case AgentTokenStatus.Expired:
                limiter.Forget(secret.Hash);
                return Reject(CredentialErrors.AgentTokenExpired,
                    $"The agent token {found.Id} expired at {found.ExpiresAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}.", "expired");
        }

        limiter.Remember(secret.Hash);
        if (membership is null || membership.OrganizationId != found.OrganizationId || !ApiRoles.TryParse(membership.Role, out var role))
        {
            return Reject(CredentialErrors.AgentTokenIssuerInactive,
                $"The person who issued the agent token {found.Id} is no longer a member of its organization.", "issuer_inactive");
        }

        return new AgentTokenOutcome(new CheckedAgentToken(found, role), null, null, null);
    }

    private AgentTokenOutcome Reject(ErrorDefinition error, string detail, string reason, IReadOnlyDictionary<string, string>? headers = null)
    {
        metrics.Rejected(reason);
        return new AgentTokenOutcome(null, error, detail, headers);
    }

    [LoggerMessage(Message = "An agent token could not be checked; answering service.unavailable")]
    private static partial void LogLookupFailed(ILogger logger, LogLevel level, Exception exception);
}
