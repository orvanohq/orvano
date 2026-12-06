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

    public static readonly ErrorDefinition CsrfFailed = Orvano.Infrastructure.Api.Access.AccessErrors.CsrfFailed;

    public static readonly ErrorDefinition CurrentPasswordWrong = new("account.current_password_wrong", 403, "Current password is wrong",
        "A password change needs the account's current password, and the one sent is wrong. Wrong guesses count toward the sign in lock.",
        "Enter your current password exactly, then try again.");

    public static readonly ErrorDefinition Busy = new("auth.busy", 503, "Too many sign ins at once",
        "The server is checking too many passwords at once. Retry after `Retry-After` seconds.",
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

    public static IReadOnlyList<ErrorDefinition> All { get; } =
        [RefreshTokenInvalid, RefreshTokenReused, UserNotFound, UserEmailTaken, SigningKeyNotFound, SigningKeyCurrent, SigningKeyLimitReached,
        RoleRequired, ScopeRequired, InvitationNotFound, InvitationInvalid, InvitationExpired, InvitationEmailTaken, SetupTokenInvalid, SetupAlreadyClaimed, InvalidCredentials, SignInThrottled, CsrfFailed, CurrentPasswordWrong, Busy, HttpsRequired];
}
