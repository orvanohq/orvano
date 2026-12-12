using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Api.Access;

/// <summary>
/// "A credential was sent and refused", left on <c>HttpContext.Features</c> by a stage in <c>Identify</c> (spec 0013).
/// The stage sets no caller and answers nothing itself: Auth's <c>Authorize</c> answers this error, after the rate limit
/// has counted the request, on any endpoint that needs a caller.
/// </summary>
/// <param name="Error">The error to answer.</param>
/// <param name="Detail">The <c>detail</c> of the answer.</param>
/// <param name="Headers">Extra headers, such as <c>Retry-After</c>, or <see langword="null"/>.</param>
public sealed record RejectedCredential(ErrorDefinition Error, string Detail, IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>
/// The credential errors of spec 0013, the access token errors of spec 0016 and the agent token errors of spec 0033. They
/// live here, beside the marks that declare them; the module that sets them registers them (<see cref="All"/> the
/// Projects module, <see cref="TokenRefusals"/> the Auth module, <see cref="AgentRefusals"/> the Ai module).
/// </summary>
public static class CredentialErrors
{
    private const string Docs = "/docs/start/api-keys/";
    private const string SessionDocs = "/docs/start/sessions/";

    /// <summary><c>api_key.invalid</c>: the secret has the wrong form, or no key has it.</summary>
    public static readonly ErrorDefinition ApiKeyInvalid = new("api_key.invalid", 401, "API key not valid",
        "The `Authorization` header holds a key that does not have the form of an Orvano server key, or that no key of this server has. A deleted project's keys answer this too.",
        "Check that the whole key was copied and that it belongs to this server. Create a new key if it is lost.",
        Docs);

    /// <summary><c>api_key.revoked</c>: the key was revoked.</summary>
    public static readonly ErrorDefinition ApiKeyRevoked = new("api_key.revoked", 401, "API key revoked",
        "The key exists, but someone revoked it. A revoked key never works again.",
        "Someone revoked this key. Create a new one in the project's settings.",
        Docs);

    /// <summary><c>api_key.expired</c>: the key passed its expiry, or the grace period of a roll ended.</summary>
    public static readonly ErrorDefinition ApiKeyExpired = new("api_key.expired", 401, "API key expired",
        "The key passed its expiry, or the grace period after it was rolled ended. The `detail` says when it expired.",
        "Create a new key, or roll keys before they expire.",
        Docs);

    /// <summary><c>api_key.lookups_limited</c>: this address sent too many keys that do not exist.</summary>
    public static readonly ErrorDefinition ApiKeyLookupsLimited = new("api_key.lookups_limited", 429, "Too many unknown keys",
        "This client address (an IPv6 address counted by its /64) sent 60 keys in one minute that no key of this server has, so no key from it is checked until the minute ends. Revoked and expired keys do not count.",
        "This address sent many keys that do not exist. Fix the key your code sends, then wait Retry-After seconds.",
        Docs);

    /// <summary><c>project.mismatch</c>: the credential belongs to another project than the one in <c>Orvano-Project</c>.</summary>
    public static readonly ErrorDefinition ProjectMismatch = new("project.mismatch", 403, "Wrong project for this credential",
        "The credential belongs to one project, and the `Orvano-Project` header names another. A key works only in its own project.",
        "Remove the Orvano-Project header, or use a key of that project.",
        Docs);

    /// <summary><c>auth.token_invalid</c>: the bearer token is not a well formed access token, names no live key, or fails its signature.</summary>
    public static readonly ErrorDefinition TokenInvalid = new("auth.token_invalid", 401, "Access token not valid",
        "The `Authorization` header holds a bearer token that is not an Orvano access token of this server: its form, header or claims are wrong, the signing key it names is unknown or retired, or its signature does not verify.",
        "Sign in again. If you verify tokens yourself, fetch the project's JWKS again.",
        SessionDocs);

    /// <summary><c>auth.token_expired</c>: the access token is well formed and its <c>exp</c> has passed.</summary>
    public static readonly ErrorDefinition TokenExpired = new("auth.token_expired", 401, "Access token expired",
        "The access token's `exp` is not later than now. Access tokens live 15 minutes unless the instance changed it; the `detail` says when this one expired.",
        "Refresh the session with POST /v1/auth/sessions/refresh, then retry.",
        SessionDocs);

    /// <summary><c>auth.session_ended</c>: the access token is genuine, and its session is gone or expired.</summary>
    public static readonly ErrorDefinition SessionEnded = new("auth.session_ended", 401, "Session ended",
        "The access token is genuine, but its session no longer works: the user signed out or was signed out, the session passed its idle or absolute limit, or the project was deleted.",
        "The user signed out, was signed out, or the session expired. Sign in again.",
        SessionDocs);

    /// <summary><c>auth.token_lookups_limited</c>: this address sent too many tokens that do not exist.</summary>
    public static readonly ErrorDefinition TokenLookupsLimited = new("auth.token_lookups_limited", 429, "Too many unknown tokens",
        "This client address (an IPv6 address counted by its /64) sent 60 tokens in one minute that named no live signing key, failed their signature, or matched no refresh token, so no such token from it is looked up until the minute ends. Expired tokens and ended sessions do not count.",
        "This address sent many tokens that do not exist. Fix the token your code sends, then wait Retry-After seconds.",
        SessionDocs);

    /// <summary><c>auth.cli_token_invalid</c>: the <c>orl_</c> token is malformed, unknown, ended or expired (spec 0031).</summary>
    public static readonly ErrorDefinition CliTokenInvalid = new("auth.cli_token_invalid", 401, "CLI token not valid",
        "The `Authorization` header holds a CLI login token (`orl_...`) that is malformed, matches no CLI login of this server, or belongs to one that ended: signed out, signed out everywhere, ended by a password change or reset, idle too long, or past its lifetime.",
        "Run orvano login to sign the CLI in again.",
        "/docs/cli/reference/");

    private const string AgentDocs = "/docs/start/agent-tokens/";

    /// <summary><c>agent_token.invalid</c>: the token has the wrong form, or no agent token has it (spec 0033).</summary>
    public static readonly ErrorDefinition AgentTokenInvalid = new("agent_token.invalid", 401, "Agent token not valid",
        "The `Authorization` header holds an agent token (`ora_...`) that does not have the form of one, or that no agent token of this server has. A deleted project's tokens answer this too.",
        "Check that the whole token was copied and belongs to this server. Ask for a new one if it is lost.",
        AgentDocs);

    /// <summary><c>agent_token.revoked</c>: the token was revoked (spec 0033).</summary>
    public static readonly ErrorDefinition AgentTokenRevoked = new("agent_token.revoked", 401, "Agent token revoked",
        "The agent token exists, but a person, the agent itself, or the end of its issuer's access revoked it. A revoked token never works again.",
        "This token was revoked. Ask the person who issued it for a new one.",
        AgentDocs);

    /// <summary><c>agent_token.expired</c>: the token passed its expiry (spec 0033).</summary>
    public static readonly ErrorDefinition AgentTokenExpired = new("agent_token.expired", 401, "Agent token expired",
        "The agent token passed its expiry. The `detail` says when it expired.",
        "Ask for a new token. Tokens last 8 hours unless issued for longer.",
        AgentDocs);

    /// <summary><c>agent_token.issuer_inactive</c>: the person who issued the token is no longer a member (spec 0033).</summary>
    public static readonly ErrorDefinition AgentTokenIssuerInactive = new("agent_token.issuer_inactive", 401, "Issuer no longer a member",
        "The person who issued this agent token is no longer a member of the token's organization, or their account was deleted. A token never outlives its issuer's access.",
        "The person who issued this token left the organization. Ask a current member for a new one.",
        AgentDocs);

    /// <summary><c>agent_token.lookups_limited</c>: this address sent too many agent tokens that do not exist (spec 0033).</summary>
    public static readonly ErrorDefinition AgentTokenLookupsLimited = new("agent_token.lookups_limited", 429, "Too many unknown tokens",
        "This client address (an IPv6 address counted by its /64) sent 60 agent tokens in one minute that no token of this server has, so no agent token from it is checked until the minute ends. Revoked and expired tokens do not count.",
        "Fix the token your agent sends, then wait Retry-After seconds.",
        AgentDocs);

    private const string FunctionKeyDocs = "/docs/functions/calling-functions/";

    /// <summary><c>auth.function_key_invalid</c>: an <c>orf_</c> token that is not a function key Orvano issued (spec 0062).</summary>
    public static readonly ErrorDefinition FunctionKeyInvalid = new("auth.function_key_invalid", 401, "Function key not valid",
        "The Authorization header holds a token that starts with orf_ but is not a function key Orvano issued: its form or signature is wrong, or the master key changed since.",
        "Use the Orvano-Key header of the call you are serving, as it came.",
        FunctionKeyDocs);

    /// <summary><c>auth.function_key_expired</c>: the function key passed its expiry (spec 0062).</summary>
    public static readonly ErrorDefinition FunctionKeyExpired = new("auth.function_key_expired", 401, "Function key expired",
        "The function key expired: a key lives for its call's timeout plus Functions:Calls:KeyGrace. The detail says when.",
        "Call Orvano while serving the call, not after it ended.",
        FunctionKeyDocs);

    /// <summary>The two answers to a refused function key (spec 0062), declared on every operation that needs a caller.</summary>
    public static IReadOnlyList<ErrorDefinition> FunctionKeyRefusals { get; } = [FunctionKeyInvalid, FunctionKeyExpired];

    /// <summary>The five answers to a refused agent token (spec 0033), declared on every operation that needs a caller.</summary>
    public static IReadOnlyList<ErrorDefinition> AgentRefusals { get; } =
        [AgentTokenInvalid, AgentTokenRevoked, AgentTokenExpired, AgentTokenIssuerInactive, AgentTokenLookupsLimited];

    /// <summary>The four answers to a refused key, declared on every operation that needs a caller.</summary>
    public static IReadOnlyList<ErrorDefinition> KeyRefusals { get; } = [ApiKeyInvalid, ApiKeyRevoked, ApiKeyExpired, ApiKeyLookupsLimited];

    /// <summary>The four answers to a refused access token (spec 0016), declared on every operation that needs a caller.</summary>
    public static IReadOnlyList<ErrorDefinition> TokenRefusals { get; } = [TokenInvalid, TokenExpired, SessionEnded, TokenLookupsLimited];

    /// <summary>The answer to a refused CLI login token (spec 0031), declared on every operation that needs a caller.</summary>
    public static IReadOnlyList<ErrorDefinition> CliRefusals { get; } = [CliTokenInvalid];

    /// <summary>Every answer to a refused credential: the key, token, CLI token, agent token and function key refusals.</summary>
    public static IReadOnlyList<ErrorDefinition> Refusals { get; } = [.. KeyRefusals, .. TokenRefusals, .. CliRefusals, .. AgentRefusals, .. FunctionKeyRefusals];

    /// <summary>
    /// The answers to a refused forwarding key (spec 0026, AC-14), declared on every <c>client</c> and <c>server</c>
    /// operation in a project, anonymous ones included. A malformed header pair answers the platform's
    /// <c>request.invalid</c>.
    /// </summary>
    public static IReadOnlyList<ErrorDefinition> ForwardingRefusals { get; } = [.. KeyRefusals, AccessErrors.ScopeRequired, ProjectMismatch];

    /// <summary>Every code here, for registration.</summary>
    public static IReadOnlyList<ErrorDefinition> All { get; } = [.. KeyRefusals, ProjectMismatch];
}

/// <summary>Reads a refusal's <c>Retry-After</c> header back as a wait, for a credential check outside a request (spec 0042).</summary>
public static class CredentialRetry
{
    /// <summary>The seconds in <c>Retry-After</c>, or <see langword="null"/>.</summary>
    public static TimeSpan? Of(IReadOnlyDictionary<string, string>? headers) =>
        headers is not null && headers.TryGetValue(Orvano.Wire.Api.ApiHeaders.RetryAfter, out var value)
            && int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(seconds)
            : null;
}
