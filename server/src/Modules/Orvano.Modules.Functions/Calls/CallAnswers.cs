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
        "Vary", "Retry-After", "WWW-Authenticate", "Link", "Allow",
    };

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

    /// <summary>Whether a status is one a function may answer.</summary>
    public static bool IsValidStatus(int status) => status is >= 200 and <= 599;

    /// <summary>Whether a status carries no body.</summary>
    public static bool HasNoBody(int status, string method) =>
        status is 204 or 304 || string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether an answer header passes.</summary>
    public static bool IsAllowed(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (Allowed.Contains(name))
        {
            return true;
        }

        var lower = name.ToLowerInvariant();
        return lower.StartsWith("x-", StringComparison.Ordinal)
            && !RefusedX.Contains(lower, StringComparer.Ordinal)
            && !RefusedXPrefixes.Any(p => lower.StartsWith(p, StringComparison.Ordinal));
    }

    /// <summary>The kept headers with the secrets replaced.</summary>
    public static Dictionary<string, string> Headers(IReadOnlyDictionary<string, string>? headers, IReadOnlyList<string> secrets)
    {
        var kept = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            if (IsAllowed(name))
            {
                kept[name] = RedactText(value, secrets);
            }
        }

        return kept;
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
