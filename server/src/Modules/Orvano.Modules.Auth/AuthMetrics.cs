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
    }

    public void SigningKeyCreated() => _signingKeys.Add(1);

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
