using System.Net;
using Orvano.Modules.Auth.Users;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.UserSessions;

/// <summary>How to start a session for a user your backend has already checked.</summary>
internal sealed class CreateUserSessionRequest
{
    /// <summary>The user's IP address as your backend saw it (IPv4 or IPv6), or leave it out.</summary>
    public string? Ip { get; init; }

    /// <summary>The user's browser or app as your backend saw it, or leave it out. Cut to 512 characters.</summary>
    public string? UserAgent { get; init; }
}

/// <summary>The refresh token to swap for a new pair of tokens.</summary>
internal sealed class RefreshSessionRequest
{
    /// <summary>The session's newest refresh token, <c>orr_</c> and 48 characters.</summary>
    public string? RefreshToken { get; init; }
}

/// <summary>An end user's session: one signed in device. Never its tokens.</summary>
/// <param name="Id">The session; starts with <c>uss_</c>. Its access tokens carry it as <c>sid</c>.</param>
/// <param name="UserId">The user it signs in.</param>
/// <param name="SignInMethod">How the user signed in: <c>server</c> (a server key started it) or <c>password</c>.</param>
/// <param name="Ip">The IP address given when it started, or <see langword="null"/>.</param>
/// <param name="UserAgent">The user agent given when it started, or <see langword="null"/>.</param>
/// <param name="CreatedAt">When it started.</param>
/// <param name="LastRefreshedAt">When its refresh token was last swapped; the idle limit counts from here.</param>
/// <param name="IdleExpiresAt">When it ends unless refreshed first: the earlier of the idle limit and <paramref name="ExpiresAt"/>.</param>
/// <param name="ExpiresAt">When it ends however often it refreshes. Never moves.</param>
internal sealed record UserSessionBody(
    UserSessionId Id,
    UserId UserId,
    string SignInMethod,
    string? Ip,
    string? UserAgent,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastRefreshedAt,
    DateTimeOffset IdleExpiresAt,
    DateTimeOffset ExpiresAt)
{
    public static UserSessionBody From(UserSession session, TimeSpan idleTimeout) =>
        new(session.Id, session.UserId, session.SignInMethod, session.Ip?.ToString(), session.UserAgent, session.CreatedAt, session.LastRefreshedAt,
            session.IdleExpiresAt(idleTimeout), session.ExpiresAt);
}

/// <summary>A signed in user's session and the user.</summary>
/// <param name="Session">The session.</param>
/// <param name="User">The user.</param>
internal sealed record CurrentUserSessionBody(UserSessionBody Session, UserBody User);

/// <summary>
/// A session's tokens, shown in this answer only. Send the access token as <c>Authorization: Bearer &lt;token&gt;</c>;
/// swap the refresh token for a new pair before the access token expires.
/// </summary>
/// <param name="AccessToken">An ES256 JWT for this user, valid until <paramref name="AccessTokenExpiresAt"/>. <see langword="null"/> in a dry run.</param>
/// <param name="TokenType">Always <c>Bearer</c>.</param>
/// <param name="ExpiresIn">Seconds until the access token expires.</param>
/// <param name="AccessTokenExpiresAt">When the access token expires, on a whole second.</param>
/// <param name="RefreshToken">The refresh token, <c>orr_</c> and 48 characters. It works once: store this one and drop the old one. <see langword="null"/> in a dry run.</param>
/// <param name="Session">The session.</param>
/// <param name="User">The user.</param>
internal sealed record UserTokensBody(
    string? AccessToken,
    string TokenType,
    long ExpiresIn,
    DateTimeOffset AccessTokenExpiresAt,
    string? RefreshToken,
    UserSessionBody Session,
    UserBody User);

/// <summary>Reads the optional session start fields: the address as an <see cref="IPAddress"/> and the user agent cut to 512 characters.</summary>
internal static class SessionStartFields
{
    public static bool TryReadIp(string? text, out IPAddress? address)
    {
        address = null;
        if (text is null)
        {
            return true;
        }

        return IPAddress.TryParse(text.Trim(), out address) && text.Trim().Length > 0;
    }

    public static string? UserAgent(string? text) =>
        string.IsNullOrEmpty(text) ? null : text.Length > UserSession.MaxUserAgentLength ? text[..UserSession.MaxUserAgentLength] : text;
}
