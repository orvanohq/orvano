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

    public static readonly ErrorDefinition CsrfFailed = new("auth.csrf_failed", 403, "Request not from the console",
        "A change made with a console session must come from the console itself: it needs the `Orvano-Csrf` header from the session, and its `Origin` must be this server's own.",
        "Send the request from the console. Behind a proxy, check that Api:TrustedProxies lets Orvano see the real scheme and host.");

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

    public static IReadOnlyList<ErrorDefinition> All { get; } =
        [RoleRequired, InvitationNotFound, InvitationInvalid, InvitationExpired, InvitationEmailTaken, SetupTokenInvalid, SetupAlreadyClaimed, InvalidCredentials, SignInThrottled, CsrfFailed, CurrentPasswordWrong, Busy, HttpsRequired];
}
