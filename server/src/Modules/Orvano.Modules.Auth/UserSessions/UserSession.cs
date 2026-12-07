using System.Net;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.UserSessions;

/// <summary>
/// A row of <c>auth.user_sessions</c> (spec 0016): one signed in device of an end user. The refresh token is held only
/// as its SHA-256; the previous token's hash is kept for one rotation, for the grace and for reuse detection. Ending a
/// session deletes its row.
/// </summary>
internal sealed class UserSession
{
    /// <summary>A server key started the session (spec 0016).</summary>
    public const string ServerMethod = "server";

    /// <summary>The user signed up, signed in or reset with an email and a password (spec 0018).</summary>
    public const string PasswordMethod = "password";

    /// <summary>The user signed in from an emailed magic link (spec 0021).</summary>
    public const string MagicLinkMethod = "magic_link";

    /// <summary>The user signed in with an emailed passcode (spec 0021).</summary>
    public const string PasscodeMethod = "passcode";

    /// <summary>Spec 0022: a Google sign in.</summary>
    public const string GoogleMethod = "google";

    /// <summary>Spec 0022: an Apple sign in.</summary>
    public const string AppleMethod = "apple";

    /// <summary>The longest user agent kept; a longer one is cut.</summary>
    public const int MaxUserAgentLength = 512;

    public UserSessionId Id { get; set; }

    public ProjectId ProjectId { get; set; }

    public UserId UserId { get; set; }

    public byte[] RefreshTokenHash { get; set; } = [];

    public byte[]? PreviousTokenHash { get; set; }

    public DateTimeOffset? RotatedAt { get; set; }

    /// <summary>The current refresh token protected for the grace; never readable without the project's data key.</summary>
    public byte[]? GraceToken { get; set; }

    public string SignInMethod { get; set; } = ServerMethod;

    public IPAddress? Ip { get; set; }

    public string? UserAgent { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset LastRefreshedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>The earlier of the idle limit and the absolute limit.</summary>
    public DateTimeOffset IdleExpiresAt(TimeSpan idleTimeout) => Min(LastRefreshedAt + idleTimeout, ExpiresAt);

    /// <summary>Whether the session passed its idle or absolute limit at <paramref name="now"/>.</summary>
    public bool IsExpired(DateTimeOffset now, TimeSpan idleTimeout) => IsExpired(LastRefreshedAt, ExpiresAt, now, idleTimeout);

    public static bool IsExpired(DateTimeOffset lastRefreshedAt, DateTimeOffset expiresAt, DateTimeOffset now, TimeSpan idleTimeout) =>
        now >= lastRefreshedAt + idleTimeout || now >= expiresAt;

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a <= b ? a : b;
}
