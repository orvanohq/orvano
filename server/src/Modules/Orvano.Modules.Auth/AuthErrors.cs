using Orvano.Wire.Errors;

namespace Orvano.Modules.Auth;

/// <summary>The Auth module's error codes (spec 0010, "Errors"). <c>auth.required</c> and <c>auth.forbidden</c> are platform codes.</summary>
internal static class AuthErrors
{
    public static readonly ErrorDefinition SetupTokenInvalid = new("setup.token_invalid", 403, "Setup token is wrong",
        "The setup token sent with the claim does not match the one this instance logged at startup (or the one set in `ORVANO_SETUP_TOKEN`). Case, spaces and dashes do not matter.",
        "Find the token with docker compose logs orvano | grep \"setup token\", then try again.",
        "/docs/start/first-run/");

    public static readonly ErrorDefinition SetupAlreadyClaimed = new("setup.already_claimed", 409, "Instance already set up",
        "This instance already has its admin account, so it cannot be claimed again.",
        "Sign in instead. If you lost the admin password, reset it on the server with the account reset-password command.",
        "/docs/start/first-run/");

    public static readonly ErrorDefinition InvalidCredentials = new("auth.invalid_credentials", 401, "Email or password is wrong",
        "No account has this email, or the password is wrong. The answer is the same in both cases.",
        "Check the email and the password. A lost password is reset on the server with the account reset-password command.",
        "/docs/start/first-run/");

    public static readonly ErrorDefinition SignInThrottled = new("auth.sign_in_throttled", 429, "Too many failed sign ins",
        "Too many sign ins failed for this email in a short time, so it is locked for a while. Wait for `Retry-After` seconds; the right password is refused too until then.",
        "Wait for the number of seconds in Retry-After, then sign in again.",
        "/docs/start/first-run/");

    public static readonly ErrorDefinition RateLimited = new("auth.rate_limited", 429, "Too many attempts",
        "Too many sign ins, sign ups, auth emails or Google and Apple starts came from this address, or named this email, in a short time (spec 0026). The detail says which. Nothing ran: no password was checked and no email was sent. The answer is the same for an email with or without a user.",
        "Wait for the number of seconds in Retry-After, then try again. A developer can change the project's limits on the console's Auth Security page.",
        "/docs/start/abuse-protection/");

    public static readonly ErrorDefinition CsrfFailed = Orvano.Infrastructure.Api.Access.AccessErrors.CsrfFailed;

    public static readonly ErrorDefinition CurrentPasswordWrong = new("account.current_password_wrong", 403, "Current password is wrong",
        "A password change needs the account's current password, and the one sent is wrong. Wrong guesses count toward the sign in lock.",
        "Enter your current password exactly, then try again.");

    public static readonly ErrorDefinition Busy = new("auth.busy", 503, "Too many sign ins at once",
        "The server is checking too many passwords at once, or a passwordless, Google or Apple sign in lost a race with another change to the same user (specs 0021 and 0022). Retry after `Retry-After` seconds.",
        "Retry in a second.");

    public static readonly ErrorDefinition HttpsRequired = new("auth.https_required", 400, "HTTPS required",
        "Signing in or claiming the instance over plain HTTP is refused outside `localhost`, because the browser would drop the session cookie.",
        "Serve Orvano over HTTPS (the Compose stack does), or use localhost.",
        "/docs/start/first-run/");

    public static readonly ErrorDefinition RoleRequired = Orvano.Infrastructure.Api.Access.AccessErrors.RoleRequired;

    public static readonly ErrorDefinition ScopeRequired = Orvano.Infrastructure.Api.Access.AccessErrors.ScopeRequired;

    public static readonly ErrorDefinition InvitationNotFound = new("invitation.not_found", 404, "Invitation not found",
        "No invitation has this ID. It may have been accepted, revoked or replaced by a new one, or it never existed.",
        "List the invitations to find the right ID.",
        "/docs/start/members-and-roles/");

    public static readonly ErrorDefinition InvitationInvalid = new("invitation.invalid", 404, "Invite link not valid",
        "The invite link's token matches no invitation: it was used, revoked or replaced by a newer link, or it was never made.",
        "Ask an admin for a new link. If you already joined, sign in.",
        "/docs/start/members-and-roles/");

    public static readonly ErrorDefinition InvitationExpired = new("invitation.expired", 410, "Invite link expired",
        "The invitation's `expires_at` has passed, so its link no longer works.",
        "Ask an admin for a new link.",
        "/docs/start/members-and-roles/");

    public static readonly ErrorDefinition InvitationEmailTaken = new("invitation.email_taken", 409, "Already a member",
        "An account with this email exists already, so it cannot be invited.",
        "They can sign in. If they were just removed, try again in a minute.",
        "/docs/start/members-and-roles/");

    private const string SessionDocs = "/docs/start/sessions/";

    public static readonly ErrorDefinition RefreshTokenInvalid = new("auth.refresh_token_invalid", 401, "Refresh token not valid",
        "The refresh token does not have the form of an Orvano refresh token, matches no session, or belongs to another project than the one in `Orvano-Project`. A refresh token stops working once it was swapped for a new one.",
        "Sign in again. A refresh token works once; keep the newest one.",
        SessionDocs);

    public static readonly ErrorDefinition RefreshTokenReused = new("auth.refresh_token_reused", 401, "Refresh token used twice",
        "A refresh token that was already swapped for a new one came back after the grace period, which is what a stolen token looks like. The session was ended, so its tokens no longer work.",
        "The session was ended because an old refresh token came back. Sign in again, and store only the newest token.",
        SessionDocs);

    public static readonly ErrorDefinition UserNotFound = new("user.not_found", 404, "User not found",
        "The project has no user with this ID.",
        "Check the user ID; it starts with `usr_`.",
        SessionDocs);

    public static readonly ErrorDefinition UserEmailTaken = new("user.email_taken", 409, "Email already in use",
        "A user of this project already has this email, ignoring case. Emails are unique within a project.",
        "A user of this project already has this email. Get that user instead.",
        SessionDocs);

    public static readonly ErrorDefinition SigningKeyNotFound = new("signing_key.not_found", 404, "Signing key not found",
        "The project has no current or retiring signing key with this ID. A key that retired or was revoked is gone.",
        "List the project's signing keys; a retired key is gone.",
        SessionDocs);

    public static readonly ErrorDefinition SigningKeyCurrent = new("signing_key.current", 409, "This is the current key",
        "The key signs the project's new tokens, so it cannot be revoked on its own.",
        "Rotate first; to drop the current key at once, rotate with `revoke_previous`.",
        SessionDocs);

    public static readonly ErrorDefinition SigningKeyLimitReached = new("signing_key.limit_reached", 409, "Too many signing keys",
        "The project already holds 5 signing keys that are current or retiring, the most a project may hold.",
        "Wait until a retiring key retires, or rotate with `revoke_previous`.",
        SessionDocs);

    private const string PasswordDocs = "/docs/start/password-sign-in/";

    private const string PasswordlessDocs = "/docs/start/passwordless-sign-in/";

    public static readonly ErrorDefinition PasscodeInvalid = new("auth.passcode_invalid", 400, "Code not valid",
        "The passcode is not the current one for this email: it is wrong, expired, used, replaced by a newer code, or ended by 5 wrong tries.",
        "The code is wrong, expired, used, or replaced by a newer one, and 5 wrong tries end it. Ask for a new code.",
        PasswordlessDocs);

    public static readonly ErrorDefinition EmailTokenInvalid = new("auth.email_token_invalid", 400, "Link not valid",
        "The token from the emailed link is not one this project issued, or it was used, replaced by a newer link, or expired.",
        "The link was used, replaced by a newer one, or expired. Ask for a new email.",
        PasswordDocs);

    public static readonly ErrorDefinition EmailNotConfigured = new("auth.email_not_configured", 409, "Email is not set up",
        "This instance has no SMTP settings, so it cannot send the email this operation needs.",
        "This instance cannot send email yet. An admin sets up SMTP in Instance settings, Email.",
        PasswordDocs);

    public static readonly ErrorDefinition EmailAlreadyVerified = new("auth.email_already_verified", 409, "Email already verified",
        "The user's email is already verified, so there is no link to send.",
        "Nothing to do; the user's email is verified.",
        PasswordDocs);

    public static readonly ErrorDefinition UserCurrentPasswordWrong = new("auth.current_password_wrong", 403, "Current password is wrong",
        "A password change needs the user's current password, and the one sent is wrong. Wrong guesses count toward the user's sign in lock.",
        "Check the current password. Repeated failures lock the email for a while.",
        PasswordDocs);

    public static readonly ErrorDefinition PasswordNotSet = new("auth.password_not_set", 409, "No password yet",
        "The user has no password to change: a server key made the user, or they sign in another way.",
        "This user has no password. Send a password reset email to set one.",
        PasswordDocs);

    public static readonly ErrorDefinition UserEmailMissing = new("user.email_missing", 409, "User has no email",
        "The user has no email, so there is nothing to verify.",
        "Only a user with an email can verify it.",
        PasswordDocs);

    /// <summary>The <c>409</c> of the console password recovery when the instance cannot send email (spec 0024).</summary>
    public static readonly ErrorDefinition AccountEmailNotConfigured = new("account.email_not_configured", 409, "Email is not set up",
        "This instance has no SMTP settings, so it cannot email a password reset link.",
        "Ask an admin to set up SMTP in Instance settings, or reset the password on the server with the account reset-password command.",
        AccountEmailDocs);

    /// <summary>Any console reset token that does not work, whatever the reason (spec 0024).</summary>
    public static readonly ErrorDefinition AccountResetTokenInvalid = new("account.reset_token_invalid", 400, "Reset link not valid",
        "The reset link is wrong, was used, was replaced by a newer one, or expired.",
        "Ask for a new reset link from the sign in page.",
        AccountEmailDocs);

    private const string AccountEmailDocs = "/docs/start/account-emails/";

    private const string OAuthDocs = "/docs/start/google-and-apple-sign-in/";

    public static readonly ErrorDefinition OAuthProviderDisabled = new("auth.oauth_provider_disabled", 409, "Sign in method not set up",
        "The project has no saved settings for this provider, or they are turned off (`enabled: false`), so nobody can sign in with it.",
        "Save the provider's credentials and turn it on for this project.",
        OAuthDocs);

    public static readonly ErrorDefinition OAuthProviderUnavailable = new("auth.oauth_provider_unavailable", 503, "Provider not reachable",
        "Orvano could not read the provider's discovery document or keys, or its token endpoint did not answer in time or answered `429` or `5xx`. Retry after `Retry-After` seconds.",
        "Google or Apple could not be reached; try again shortly.",
        OAuthDocs);

    public static readonly ErrorDefinition OAuthStateInvalid = new("auth.oauth_state_invalid", 400, "Sign in expired",
        "The provider sent the browser back with a `state` that matches no current sign in of this provider: it was finished, replaced, or older than `Auth:OAuth:FlowLifetime`, or its page is no longer a registered web platform.",
        "This sign in was finished, replaced or too old. Go back to the app and start again.",
        OAuthDocs);

    public static readonly ErrorDefinition OAuthCodeInvalid = new("auth.oauth_code_invalid", 400, "Sign in code not valid",
        "The `code` is not one this project issued, it was used, it expired, or the `code_verifier` does not match the challenge the sign in started with. A wrong verifier ends the code.",
        "Start the sign in again from this page; a code works once and only for the page that started it.",
        OAuthDocs);

    public static readonly ErrorDefinition OAuthEmailUnverified = new("auth.oauth_email_unverified", 403, "Email not verified",
        "The provider did not say this account's email is verified (or sent none), so Orvano neither creates a user for it nor joins it to a user with that email.",
        "The provider has not verified this account's email. Verify it there, or sign in another way.",
        OAuthDocs);

    public static readonly ErrorDefinition IdentityConflict = new("auth.identity_conflict", 409, "Another account is linked",
        "The user with this email already signs in with a different account of this provider. A user has at most one account per provider.",
        "This user already signs in with a different account of this provider.",
        OAuthDocs);

    public static readonly ErrorDefinition OAuthNoAccount = new("auth.oauth_no_account", 403, "No account",
        "No user has this provider account or its email, and the sign in was started with `create_user: false`.",
        "No user has this account or email, and this sign in does not create one.",
        OAuthDocs);

    public static readonly ErrorDefinition OAuthCancelled = new("auth.oauth_cancelled", 400, "Sign in cancelled",
        "The person cancelled at the provider. Sent only as `orvano_error` in the redirect to the app's page.",
        "The person cancelled at the provider (redirect only).",
        OAuthDocs);

    public static readonly ErrorDefinition OAuthFailed = new("auth.oauth_failed", 502, "Sign in failed",
        "The provider answered with an error, or its answer could not be used (the code exchange failed, or the ID token did not check out). Sent only as `orvano_error` in the redirect to the app's page.",
        "The provider's answer could not be used; check the credentials and the callback URL (redirect only).",
        OAuthDocs);

    public static readonly ErrorDefinition IdTokenInvalid = new("auth.id_token_invalid", 400, "ID token not valid",
        "The ID token from Google's or Apple's sign in sheet did not pass a check, or it was already used. `detail` names the first check that failed: `signature`, `issuer`, `audience`, `expired`, `issued_at`, `subject`, `nonce` or `used`. A token works once.",
        "Sign in again to get a fresh token. For `audience`, add the app's client ID or bundle ID to the provider's `native_client_ids`; for `nonce`, send the raw nonce whose SHA-256 the app gave the sign in sheet.",
        OAuthDocs);

    public static IReadOnlyList<ErrorDefinition> OAuthCodes { get; } =
        [OAuthProviderDisabled, OAuthProviderUnavailable, OAuthStateInvalid, OAuthCodeInvalid, OAuthEmailUnverified, IdentityConflict, OAuthNoAccount, OAuthCancelled, OAuthFailed,
        IdTokenInvalid];

    private const string UsersDocs = "/docs/start/users-and-labels/";

    public static readonly ErrorDefinition UserBlocked = new("auth.user_blocked", 403, "Account blocked",
        "The app's operator blocked this user, so no sign in method starts a session for them. Sent only after the credential itself checked out; nothing was counted or changed.",
        "The app's operator blocked this account; contact them.",
        UsersDocs);

    public static readonly ErrorDefinition MethodDisabled = new("auth.method_disabled", 403, "Sign in method turned off",
        "This project turned this sign in method off (email and password, magic link or passcode). Nothing was counted or sent.",
        "Turn it on in the console's Sign in methods page, or sign in another way.",
        UsersDocs);

    public static readonly ErrorDefinition SignUpDisabled = new("auth.sign_up_disabled", 403, "Sign ups closed",
        "This project closed new sign ups, and this request would have created a user. Existing users still sign in.",
        "New accounts are closed for this app; a developer can open them on the Sign in methods page.",
        UsersDocs);

    public static readonly ErrorDefinition UserSessionNotFound = new("user_session.not_found", 404, "Session not found",
        "The user has no live session with this ID: it ended, expired, or belongs to another user.",
        "List the user's sessions to find a live one; session IDs start with `uss_`.",
        UsersDocs);

    public static readonly ErrorDefinition UserIdentityNotFound = new("user.identity_not_found", 404, "Identity not found",
        "The user has no Google or Apple account with this ID.",
        "Get the user to see their identities; identity IDs start with `idn_`.",
        UsersDocs);

    public static readonly ErrorDefinition UserLastSignInMethod = new("user.last_sign_in_method", 409, "Last way to sign in",
        "This is the user's only way to sign in: they have no email, and this is their last Google or Apple account.",
        "Give the user an email first, then remove the account.",
        UsersDocs);

    public static IReadOnlyList<ErrorDefinition> UserAdminCodes { get; } =
        [UserBlocked, MethodDisabled, SignUpDisabled, UserSessionNotFound, UserIdentityNotFound, UserLastSignInMethod];

    private const string CliDocs = "/docs/cli/reference/";

    public static readonly ErrorDefinition CliLoginNotFound = new("auth.cli_login_not_found", 404, "CLI sign in not found",
        "No CLI sign in request has this code, or it expired, was already used, or was ended because the account's password changed. A request lives 10 minutes unless the instance changed it.",
        "Run orvano login again to get a new code.",
        CliDocs);

    public static readonly ErrorDefinition CliLoginDecided = new("auth.cli_login_decided", 409, "CLI sign in already decided",
        "This CLI sign in request was already approved or denied. A decision is final.",
        "Run orvano login again if you need a new code.",
        CliDocs);

    public static readonly ErrorDefinition CliLoginPending = new("auth.cli_login_pending", 409, "CLI sign in not approved yet",
        "Nobody has approved or denied this CLI sign in request in the console yet. Ask again after `Retry-After` seconds.",
        "Approve the code in the console, then poll again after Retry-After seconds.",
        CliDocs);

    public static readonly ErrorDefinition CliLoginSlowDown = new("auth.cli_login_slow_down", 429, "Polling too fast",
        "This CLI sign in request was polled sooner than its interval allows, so its interval grew by 5 seconds. `Retry-After` holds the new interval.",
        "Wait Retry-After seconds between polls.",
        CliDocs);

    public static readonly ErrorDefinition CliLoginDenied = new("auth.cli_login_denied", 403, "CLI sign in denied",
        "Someone denied this CLI sign in request in the console, so it gives no token.",
        "If that was a mistake, run orvano login again and approve the new code.",
        CliDocs);

    public static readonly ErrorDefinition CliLoginThrottled = new("auth.cli_login_throttled", 429, "Too many CLI sign ins",
        "Too many CLI sign in requests are waiting from this address or on this instance, or this account looked up too many codes that do not exist. The detail says which.",
        "Wait for the number of seconds in Retry-After, then try again. Check that you typed the code your terminal shows.",
        CliDocs);

    /// <summary>Every CLI sign in code (spec 0031).</summary>
    public static IReadOnlyList<ErrorDefinition> CliLoginCodes { get; } = [CliLoginNotFound, CliLoginDecided, CliLoginPending, CliLoginSlowDown, CliLoginDenied, CliLoginThrottled];

    public static IReadOnlyList<ErrorDefinition> All { get; } =
        [.. CliLoginCodes, .. OAuthCodes, .. UserAdminCodes, EmailTokenInvalid, PasscodeInvalid, EmailNotConfigured, EmailAlreadyVerified, UserCurrentPasswordWrong, PasswordNotSet, UserEmailMissing,
        RefreshTokenInvalid, RefreshTokenReused, UserNotFound, UserEmailTaken, SigningKeyNotFound, SigningKeyCurrent, SigningKeyLimitReached,
        RoleRequired, ScopeRequired, InvitationNotFound, InvitationInvalid, InvitationExpired, InvitationEmailTaken, SetupTokenInvalid, SetupAlreadyClaimed, InvalidCredentials, SignInThrottled, RateLimited, CsrfFailed, CurrentPasswordWrong, Busy, HttpsRequired, AccountEmailNotConfigured, AccountResetTokenInvalid];
}
