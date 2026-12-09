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
    private readonly Counter<long> _userSignIns;
    private readonly Counter<long> _userSignUps;
    private readonly Counter<long> _breachChecks;
    private readonly Counter<long> _emailTokensIssued;
    private readonly Counter<long> _emailTokensUsed;
    private readonly Counter<long> _passcodeFailures;
    private readonly Counter<long> _passwordlessUsersCreated;
    private readonly Counter<long> _accountPasswordResets;
    private readonly Counter<long> _unprovenPasswordsCleared;
    private readonly Counter<long> _userPasswordChanges;
    private readonly Counter<long> _oauthFlowsStarted;
    private readonly Counter<long> _oauthCallbacks;
    private readonly Counter<long> _oauthSignIns;
    private readonly Counter<long> _idTokenSignIns;
    private readonly Counter<long> _limitRefusals;
    private readonly Counter<long> _limitEvictions;
    private readonly Counter<long> _userChanges;
    private readonly Counter<long> _signInRefusals;
    private readonly Counter<long> _agentDryRunRefused;
    private readonly Counter<long> _cliLogins;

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
        _userSignIns = meter.CreateCounter<long>("orvano.auth.user_sign_ins", description: "End user password sign ins, by outcome (spec 0018).");
        _userSignUps = meter.CreateCounter<long>("orvano.auth.user_sign_ups", description: "End user password sign ups, by whether a verification email was sent (spec 0018).");
        _breachChecks = meter.CreateCounter<long>("orvano.auth.breach_checks", description: "Breached password checks, by result (spec 0018).");
        _emailTokensIssued = meter.CreateCounter<long>("orvano.auth.email_tokens.issued", description: "Verification and reset links sent, by kind (spec 0018).");
        _emailTokensUsed = meter.CreateCounter<long>("orvano.auth.email_tokens.used", description: "Verification and reset links used or refused, by kind and result (spec 0018).");
        _passcodeFailures = meter.CreateCounter<long>("orvano.auth.passcode_failures", description: "Wrong passcodes, by whether the try ended the code (spec 0021).");
        _passwordlessUsersCreated = meter.CreateCounter<long>("orvano.auth.passwordless_users_created", description: "End users created by a first magic link or passcode sign in, by method (spec 0021).");
        _accountPasswordResets = meter.CreateCounter<long>("orvano.auth.account_password_resets", description: "Console password recoveries and resets by email, by outcome (spec 0024).");
        _unprovenPasswordsCleared = meter.CreateCounter<long>("orvano.auth.unproven_passwords_cleared", description: "Passwords set before the email was proven, cleared by a passwordless sign in (spec 0021).");
        _userPasswordChanges = meter.CreateCounter<long>("orvano.auth.user_password_changes", description: "End user passwords changed or reset, by reason (spec 0018).");
        _oauthFlowsStarted = meter.CreateCounter<long>("orvano.auth.oauth.flows_started", description: "Google and Apple sign ins started, by provider (spec 0022).");
        _oauthCallbacks = meter.CreateCounter<long>("orvano.auth.oauth.callbacks", description: "Browsers back from Google or Apple, by provider and result (spec 0022).");
        _oauthSignIns = meter.CreateCounter<long>("orvano.auth.oauth.sign_ins", description: "Google and Apple sign in codes used or refused, by provider and result (spec 0022).");
        _idTokenSignIns = meter.CreateCounter<long>("orvano.auth.id_token_sign_ins", description: "Native Google and Apple ID token sign ins, by provider and outcome: success, invalid, refused or limited (spec 0025).");
        _limitRefusals = meter.CreateCounter<long>("orvano.auth.limit_refusals", description: "Auth requests refused by an auth limit, by limit (spec 0026).");
        _limitEvictions = meter.CreateCounter<long>("orvano.auth.limit_evictions", description: "Auth limit keys evicted because the limit tracked its most keys, by limit (spec 0026).");
        _userChanges = meter.CreateCounter<long>("orvano.auth.user_changes", description: "Changes to users by a server key or a console member, by change (spec 0027).");
        _signInRefusals = meter.CreateCounter<long>("orvano.auth.sign_in_refusals", description: "Sign ins and sign ups refused for a blocked user, a turned off method or closed sign ups, by reason (spec 0027).");
        _agentDryRunRefused = meter.CreateCounter<long>("orvano.auth.agent_dry_run_refused", description: "Changes refused because a dry run only agent token sent them without Orvano-Dry-Run: true (spec 0033).");
        _cliLogins = meter.CreateCounter<long>("orvano.auth.cli_logins", description: "CLI sign in requests, by outcome: started, approved, denied, exchanged, throttled or slow_down (spec 0031).");
    }

    public void AgentDryRunRefused() => _agentDryRunRefused.Add(1);

    public void CliLogin(string outcome) => _cliLogins.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void UserChanged(string change, int count = 1)
    {
        if (count > 0)
        {
            _userChanges.Add(count, new KeyValuePair<string, object?>("change", change));
        }
    }

    public void SignInRefused(string reason) => _signInRefusals.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void LimitRefused(string limit) => _limitRefusals.Add(1, new KeyValuePair<string, object?>("limit", limit));

    public void LimitEvicted(string limit) => _limitEvictions.Add(1, new KeyValuePair<string, object?>("limit", limit));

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

    public void UserSignIn(string outcome) => _userSignIns.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void UserSignUp(bool verification) => _userSignUps.Add(1, new KeyValuePair<string, object?>("verification", verification ? "true" : "false"));

    public void BreachCheck(string result) => _breachChecks.Add(1, new KeyValuePair<string, object?>("result", result));

    public void EmailTokenIssued(string kind) => _emailTokensIssued.Add(1, new KeyValuePair<string, object?>("kind", kind));

    public void EmailTokenUsed(string kind, string result) =>
        _emailTokensUsed.Add(1, new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("result", result));

    public void PasscodeFailure(bool exhausted) => _passcodeFailures.Add(1, new KeyValuePair<string, object?>("result", exhausted ? "exhausted" : "wrong"));

    public void PasswordlessUserCreated(string method) => _passwordlessUsersCreated.Add(1, new KeyValuePair<string, object?>("method", method));

    /// <summary>One console recovery or reset: <c>requested</c>, <c>unknown_email</c>, <c>suppressed</c>, <c>reset</c> or <c>invalid_token</c>.</summary>
    public void AccountPasswordReset(string outcome) => _accountPasswordResets.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public void UnprovenPasswordCleared() => _unprovenPasswordsCleared.Add(1);

    public void UserPasswordChanged(string reason) => _userPasswordChanges.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void OAuthFlowStarted(string provider) => _oauthFlowsStarted.Add(1, new KeyValuePair<string, object?>("provider", provider));

    public void OAuthCallback(string provider, string result) =>
        _oauthCallbacks.Add(1, new KeyValuePair<string, object?>("provider", provider), new KeyValuePair<string, object?>("result", result));

    public void OAuthSignIn(string provider, string result) =>
        _oauthSignIns.Add(1, new KeyValuePair<string, object?>("provider", provider), new KeyValuePair<string, object?>("result", result));

    public void IdTokenSignIn(string provider, string outcome) =>
        _idTokenSignIns.Add(1, new KeyValuePair<string, object?>("provider", provider), new KeyValuePair<string, object?>("outcome", outcome));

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
