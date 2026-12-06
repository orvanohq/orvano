using System.Diagnostics.Metrics;

namespace Orvano.Modules.Auth;

/// <summary>The instruments on the <c>Orvano.Auth</c> meter (spec 0010, "Observability"). Dry runs are never counted.</summary>
internal sealed class AuthMetrics
{
    public const string MeterName = "Orvano.Auth";

    private readonly Counter<long> _signIns;
    private readonly Counter<long> _claims;
    private readonly Counter<long> _sessionsEnded;
    private readonly Histogram<double> _hashDuration;
    private readonly Counter<long> _csrfRefused;
    private readonly Counter<long> _roleDenied;
    private readonly Counter<long> _invitations;
    private readonly Counter<long> _signingKeys;
    private readonly Counter<long> _scopeDenied;
    private readonly Counter<long> _userSessionsStarted;
    private readonly Counter<long> _userSessionsRefreshed;
    private readonly Counter<long> _userSessionsEnded;
    private readonly Counter<long> _userTokensRejected;
    private readonly Counter<long> _signingKeysRotated;

    public AuthMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _signIns = meter.CreateCounter<long>("orvano.auth.sign_ins", description: "Console sign ins, by outcome.");
        _claims = meter.CreateCounter<long>("orvano.auth.claims", description: "Instance claims, by outcome.");
        _sessionsEnded = meter.CreateCounter<long>("orvano.auth.sessions.ended", description: "Console sessions ended, by reason.");
        _hashDuration = meter.CreateHistogram<double>("orvano.auth.password_hash.duration", unit: "ms", description: "Time to hash or verify one password.");
        _csrfRefused = meter.CreateCounter<long>("orvano.auth.csrf.refused", description: "Changes refused by the CSRF check, by reason.");
        _invitations = meter.CreateCounter<long>("orvano.auth.invitations", description: "Invitations created, replaced, revoked and accepted, and invite links refused, by outcome.");
        _roleDenied = meter.CreateCounter<long>("orvano.auth.role_denied", description: "Calls refused because the caller's role is too low, by the role needed.");
        _signingKeys = meter.CreateCounter<long>("orvano.auth.signing_keys.created", description: "Project signing keys made (spec 0012).");
        _scopeDenied = meter.CreateCounter<long>("orvano.auth.scope_denied", description: "Key calls refused because the key lacks the endpoint's scope, by scope (spec 0013).");
        _userSessionsStarted = meter.CreateCounter<long>("orvano.auth.user_sessions.started", description: "End user sessions started, by sign in method (spec 0016).");
        _userSessionsRefreshed = meter.CreateCounter<long>("orvano.auth.user_sessions.refreshed", description: "End user session refreshes, by whether the grace answered (spec 0016).");
        _userSessionsEnded = meter.CreateCounter<long>("orvano.auth.user_sessions.ended", description: "End user sessions ended before they expired, by reason (spec 0016).");
        _userTokensRejected = meter.CreateCounter<long>("orvano.auth.user_tokens.rejected", description: "Access and refresh tokens refused, by reason (spec 0016).");
        _signingKeysRotated = meter.CreateCounter<long>("orvano.auth.signing_keys.rotated", description: "Signing key rotations, by whether the previous keys were revoked (spec 0016).");
    }

    public void SigningKeyCreated() => _signingKeys.Add(1);

    public void UserSessionStarted(string method) => _userSessionsStarted.Add(1, new KeyValuePair<string, object?>("method", method));

    public void UserSessionRefreshed(bool grace) => _userSessionsRefreshed.Add(1, new KeyValuePair<string, object?>("grace", grace ? "true" : "false"));

    public void UserSessionsEnded(string reason, int count)
    {
        if (count > 0)
        {
            _userSessionsEnded.Add(count, new KeyValuePair<string, object?>("reason", reason));
        }
    }

    public void UserTokenRejected(string reason) => _userTokensRejected.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void SigningKeyRotated(bool revokePrevious) =>
        _signingKeysRotated.Add(1, new KeyValuePair<string, object?>("revoke_previous", revokePrevious ? "true" : "false"));

    public void ScopeDenied(string scope) => _scopeDenied.Add(1, new KeyValuePair<string, object?>("scope", scope));

    public void SignIn(string outcome) => _signIns.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void Claim(string outcome) => _claims.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void SessionsEnded(string reason, int count)
    {
        if (count > 0)
        {
            _sessionsEnded.Add(count, new KeyValuePair<string, object?>("reason", reason));
        }
    }

    public void HashDuration(string operation, TimeSpan elapsed) =>
        _hashDuration.Record(elapsed.TotalMilliseconds, new KeyValuePair<string, object?>("operation", operation));

    public void Invitation(string outcome) => _invitations.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void RoleDenied(string required) => _roleDenied.Add(1, new KeyValuePair<string, object?>("required", required));

    public void CsrfRefused(string reason) => _csrfRefused.Add(1, new KeyValuePair<string, object?>("reason", reason));
}
