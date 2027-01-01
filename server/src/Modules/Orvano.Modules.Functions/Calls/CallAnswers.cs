using System.Text;

namespace Orvano.Modules.Functions.Calls;

/// <summary>
/// What of a function's answer reaches the caller (spec 0062, AC-6): its status, the allowed headers and its body, with the
/// call's function key and user token replaced by <c>[redacted]</c>, under the headers Orvano sets. Pure.
/// </summary>
internal static class CallAnswers
{
    public const string Redacted = "[redacted]";

    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content-Type", "Content-Language", "Content-Disposition", "Content-Encoding", "Cache-Control", "Expires", "ETag", "Last-Modified", "Location",
        "Vary", "Retry-After", "WWW-Authenticate", "Link", "Allow", "Content-Range", "Accept-Ranges",
    };

    /// <summary>What a function's answer on its custom domain may also carry (spec 0083, AC-10): its cookies, security headers and CORS.</summary>
    private static readonly HashSet<string> AllowedOnDomain = new(StringComparer.OrdinalIgnoreCase)
    {
        "Set-Cookie", "Content-Security-Policy", "Content-Security-Policy-Report-Only", "Referrer-Policy", "Permissions-Policy", "Cross-Origin-Opener-Policy",
        "Cross-Origin-Embedder-Policy", "Cross-Origin-Resource-Policy", "X-Frame-Options", "Strict-Transport-Security", "Access-Control-Allow-Origin",
        "Access-Control-Allow-Credentials", "Access-Control-Allow-Methods", "Access-Control-Allow-Headers", "Access-Control-Expose-Headers",
        "Access-Control-Max-Age",
    };

    /// <summary>The one header whose repeated values the executor keeps apart, one per line (spec 0083, AC-10).</summary>
    public const string SetCookie = "Set-Cookie";

    private static readonly string[] RefusedX = ["x-frame-options", "x-content-type-options", "x-xss-protection", "x-real-ip", "x-sendfile"];

    private static readonly string[] RefusedXPrefixes = ["x-orvano-", "x-forwarded-", "x-accel-"];

    /// <summary>The headers Orvano sets on every function answer on the instance host.</summary>
    public static IReadOnlyList<(string Name, string Value)> Fixed { get; } =
    [
        ("Content-Security-Policy", "sandbox; default-src 'none'; frame-ancestors 'none'"),
        ("X-Content-Type-Options", "nosniff"),
        ("Cross-Origin-Resource-Policy", "cross-origin"),
        ("Referrer-Policy", "no-referrer"),
    ];

    /// <summary>The headers Orvano sets on a function answer on its custom domain (spec 0083, AC-10): only <c>nosniff</c>, beside <c>Orvano-Run</c>.</summary>
    public static IReadOnlyList<(string Name, string Value)> DomainFixed { get; } = [("X-Content-Type-Options", "nosniff")];

    /// <summary>Whether a status is one a function may answer.</summary>
    public static bool IsValidStatus(int status) => status is >= 200 and <= 599;

    /// <summary>Whether a status carries no body.</summary>
    public static bool HasNoBody(int status, string method) =>
        status is 204 or 205 or 304 || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether an answer header passes; <paramref name="onDomain"/> for a call on the function's custom domain.</summary>
    public static bool IsAllowed(string name, bool onDomain = false)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (Allowed.Contains(name) || (onDomain && AllowedOnDomain.Contains(name)))
        {
            return true;
        }

        var lower = name.ToLowerInvariant();
        return lower.StartsWith("x-", StringComparison.Ordinal)
            && !RefusedX.Contains(lower, StringComparer.Ordinal)
            && !(onDomain && lower == "x-content-type-options")
            && !RefusedXPrefixes.Any(p => lower.StartsWith(p, StringComparison.Ordinal));
    }

    /// <summary>The kept headers with the secrets replaced.</summary>
    public static Dictionary<string, string> Headers(IReadOnlyDictionary<string, string>? headers, IReadOnlyList<string> secrets, bool onDomain = false)
    {
        var kept = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            if (IsAllowed(name, onDomain))
            {
                kept[name] = RedactText(value, secrets);
            }
        }

        return kept;
    }

    /// <summary>
    /// One header's values as they go on the wire: <c>Set-Cookie</c> split into one value per cookie (the executor keeps them
    /// one per line), every other header its one value.
    /// </summary>
    public static string[] WireValues(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        return string.Equals(name, SetCookie, StringComparison.OrdinalIgnoreCase)
            ? value.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [value];
    }

    /// <summary>The body with every occurrence of the secrets replaced, unless it is compressed (a residual the docs name).</summary>
    public static byte[] Body(byte[] body, IReadOnlyDictionary<string, string> keptHeaders, IReadOnlyList<string> secrets)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(keptHeaders);
        if (keptHeaders.TryGetValue("Content-Encoding", out var encoding) && !string.Equals(encoding.Trim(), "identity", StringComparison.OrdinalIgnoreCase))
        {
            return body;
        }

        return RedactBytes(body, secrets);
    }

    /// <summary>Replaces each secret (longest first) in <paramref name="text"/>.</summary>
    public static string RedactText(string text, IReadOnlyList<string> secrets)
    {
        ArgumentNullException.ThrowIfNull(text);
        foreach (var secret in Order(secrets))
        {
            text = text.Replace(secret, Redacted, StringComparison.Ordinal);
        }

        return text;
    }

    /// <summary>Replaces each secret's UTF-8 bytes (longest first) in <paramref name="bytes"/>.</summary>
    public static byte[] RedactBytes(byte[] bytes, IReadOnlyList<string> secrets)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var replacement = Encoding.UTF8.GetBytes(Redacted);
        foreach (var secret in Order(secrets))
        {
            var needle = Encoding.UTF8.GetBytes(secret);
            if (bytes.AsSpan().IndexOf(needle) < 0)
            {
                continue;
            }

            using var output = new MemoryStream(bytes.Length);
            var rest = bytes.AsSpan();
            int at;
            while ((at = rest.IndexOf(needle)) >= 0)
            {
                output.Write(rest[..at]);
                output.Write(replacement);
                rest = rest[(at + needle.Length)..];
            }

            output.Write(rest);
            bytes = output.ToArray();
        }

        return bytes;
    }

    private static IEnumerable<string> Order(IReadOnlyList<string> secrets) =>
        secrets.Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.Ordinal).OrderByDescending(s => s.Length);
}
