using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Sessions;

/// <summary>A new session token: its cookie text, and the hash the database keeps.</summary>
internal sealed record NewSessionToken(string Text, byte[] Hash, string CsrfToken);

/// <summary>A valid session, as the lookup found it.</summary>
internal sealed record ValidSession(
    AccountSessionId SessionId,
    AccountId AccountId,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset ExpiresAt,
    string Email,
    string Name,
    DateTimeOffset AccountCreatedAt,
    string CsrfToken,
    string? PendingRole = null);

/// <summary>
/// The caller of a request identified by a session cookie (spec 0010, "Identify"). Its presence on
/// <see cref="HttpContext.Features"/> is what makes a caller a session caller.
/// </summary>
internal sealed record SessionCaller(ValidSession Session);

/// <summary>Set when a request carried a session cookie that was rejected, so any answer other than <c>2xx</c> clears it.</summary>
internal sealed class CookieRejectedFeature
{
    public static readonly CookieRejectedFeature Instance = new();
}

/// <summary>
/// Session tokens (spec 0010, "Tokens and formats"): 32 random bytes in base64url without padding; the database keeps
/// <c>SHA256(raw bytes)</c>; the CSRF token is <c>base64url(HMACSHA256(key: raw bytes, data: "orvano/csrf/v1"))</c>.
/// </summary>
internal sealed class SessionTokens(NpgsqlDataSource database, IOptions<AuthOptions> options)
{
    public const int TokenBytes = 32;
    public const int TokenLength = 43;
    private static readonly byte[] CsrfLabel = Encoding.UTF8.GetBytes("orvano/csrf/v1");

    private const string Lookup = """
        SELECT s.id, s.account_id, s.created_at, s.last_seen_at, s.expires_at, a.email, a.name, a.created_at, a.pending_role
        FROM auth.account_sessions s JOIN auth.accounts a ON a.id = s.account_id
        WHERE s.token_hash = $1 AND s.kind = 'console'
        """;

    public static NewSessionToken Create()
    {
        var raw = RandomNumberGenerator.GetBytes(TokenBytes);
        try
        {
            return new NewSessionToken(WebEncoders.Base64UrlEncode(raw), SHA256.HashData(raw), CsrfOf(raw));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
        }
    }

    /// <summary>The raw bytes of a cookie value, or <see langword="null"/> when it is not 43 base64url characters.</summary>
    public static byte[]? Decode(string? cookie)
    {
        if (cookie is not { Length: TokenLength } || !cookie.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            return null;
        }

        try
        {
            var raw = WebEncoders.Base64UrlDecode(cookie);
            return raw.Length == TokenBytes ? raw : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static string CsrfOf(byte[] raw) => WebEncoders.Base64UrlEncode(HMACSHA256.HashData(raw, CsrfLabel));

    /// <summary>Compares a sent CSRF header with the expected one in fixed time.</summary>
    public static bool CsrfMatches(string? sent, string expected) =>
        sent is not null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(sent), Encoding.ASCII.GetBytes(expected));

    /// <summary>
    /// The session for a cookie, or <see langword="null"/> ("rejected") when the value is malformed, matches no row, or
    /// the session is past its hard limit or idle too long at <paramref name="now"/>.
    /// </summary>
    public async Task<ValidSession?> FindValidAsync(string? cookie, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (Decode(cookie) is not { } raw)
        {
            return null;
        }

        await using var command = database.CreateCommand(Lookup);
        command.Parameters.Add(new NpgsqlParameter { Value = SHA256.HashData(raw), NpgsqlDbType = NpgsqlDbType.Bytea });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var session = new ValidSession(
            AccountSessionId.From(reader.GetGuid(0)),
            AccountId.From(reader.GetGuid(1)),
            reader.GetFieldValue<DateTimeOffset>(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetFieldValue<DateTimeOffset>(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetFieldValue<DateTimeOffset>(7),
            CsrfOf(raw),
            reader.IsDBNull(8) ? null : reader.GetString(8));
        CryptographicOperations.ZeroMemory(raw);

        return session.ExpiresAt <= now || session.LastSeenAt + options.Value.Sessions.IdleTimeout <= now ? null : session;
    }

    /// <summary>Writes <c>last_seen_at</c> when it is older than <see cref="TouchEvery"/>. Bookkeeping: no event.</summary>
    public async Task TouchIfStaleAsync(ValidSession session, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (now - session.LastSeenAt < TouchEvery)
        {
            return;
        }

        await using var command = database.CreateCommand("UPDATE auth.account_sessions SET last_seen_at = $2 WHERE id = $1 AND last_seen_at < $2");
        command.Parameters.Add(new NpgsqlParameter { Value = session.SessionId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static readonly TimeSpan TouchEvery = TimeSpan.FromMinutes(5);
}

/// <summary>Writes and clears the session cookie (spec 0010, AC-9).</summary>
internal static class SessionCookie
{
    public const string Name = ApiHeaders.SessionCookie;

    public static void Write(HttpResponse response, string token, DateTimeOffset expiresAt, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(response);
        var seconds = Math.Max(0, (long)Math.Floor((expiresAt - now).TotalSeconds));
        response.Headers.Append("Set-Cookie", $"{Name}={token}; Path=/; Max-Age={seconds}; Secure; HttpOnly; SameSite=Strict");
    }

    public static void Clear(HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.Headers.Append("Set-Cookie", $"{Name}=; Path=/; Max-Age=0; Secure; HttpOnly; SameSite=Strict");
    }

    public static string? Read(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Cookies.TryGetValue(Name, out var value) ? value : null;
    }
}

/// <summary>
/// The HTTPS guard of the claim and sign in (spec 0010, AC-9): plain HTTP is refused except to a loopback host,
/// because the browser would drop the <c>Secure</c> cookie in silence.
/// </summary>
internal static class HttpsGuard
{
    public static bool Allows(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.IsHttps)
        {
            return true;
        }

        var host = request.Host.Host;
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || host is "127.0.0.1" or "[::1]" or "::1"
            || (IPAddress.TryParse(host.Trim('[', ']'), out var address) && (address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback)));
    }
}
