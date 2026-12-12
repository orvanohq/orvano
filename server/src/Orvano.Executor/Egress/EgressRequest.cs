using System.Globalization;
using System.Text;

namespace Orvano.Executor.Egress;

/// <summary>
/// One parsed proxy request head (spec 0053, AC-7): a <c>CONNECT host:port</c> in authority form, or an absolute form
/// <c>http://</c> request. Parsing is strict on purpose: anything the rules do not name is refused.
/// </summary>
internal sealed record EgressRequest
{
    /// <summary>The longest head the proxy reads.</summary>
    public const int MaxHeadBytes = 16 * 1024;

    /// <summary>The most header lines the proxy reads.</summary>
    public const int MaxHeaders = 100;

    private static readonly HashSet<string> HopByHop = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer",
        "Transfer-Encoding", "Upgrade", "Host", "Content-Length",
    };

    public required bool IsConnect { get; init; }

    public required string Method { get; init; }

    /// <summary>The normalized host: a host name, a dotted quad or a bracketed IPv6 address.</summary>
    public required string Host { get; init; }

    public required int Port { get; init; }

    /// <summary>For a plain request: the path and query to send upstream.</summary>
    public string PathAndQuery { get; init; } = "/";

    public string Version { get; init; } = "HTTP/1.1";

    /// <summary>For a plain request: the end to end headers, in order.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; init; } = [];

    /// <summary>For a plain request: the body length from <c>Content-Length</c>.</summary>
    public long ContentLength { get; init; }

    /// <summary>The authority as the upstream <c>Host</c> header writes it.</summary>
    public string Authority => Port == 80 && !IsConnect ? Host : $"{Host}:{Port.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The head sent upstream for a plain request: origin form, the end to end headers, then
    /// <c>Host</c>, <c>Content-Length</c> and <c>Connection: close</c>.</summary>
    public byte[] UpstreamHead()
    {
        var head = new StringBuilder();
        head.Append(Method).Append(' ').Append(PathAndQuery).Append(" HTTP/1.1\r\n");
        foreach (var (name, value) in Headers)
        {
            head.Append(name).Append(": ").Append(value).Append("\r\n");
        }

        head.Append("Host: ").Append(Authority).Append("\r\n");
        if (ContentLength > 0 || Method is "POST" or "PUT" or "PATCH")
        {
            head.Append("Content-Length: ").Append(ContentLength.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }

        head.Append("Connection: close\r\n\r\n");
        return Encoding.ASCII.GetBytes(head.ToString());
    }

    /// <summary>Parses a head (the bytes up to, not including, the blank line).</summary>
    public static EgressParse Parse(ReadOnlySpan<byte> headBytes)
    {
        if (headBytes.Length > MaxHeadBytes)
        {
            return EgressParse.Fail(EgressRefusal.BadRequest);
        }

        foreach (var b in headBytes)
        {
            if (b == 0 || b > 0x7e || (b < 0x20 && b != '\r' && b != '\n' && b != '\t'))
            {
                return EgressParse.Fail(EgressRefusal.BadRequest);
            }
        }

        var lines = Encoding.ASCII.GetString(headBytes).Split("\r\n");
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length != 3 || requestLine[2] is not ("HTTP/1.1" or "HTTP/1.0") || !IsToken(requestLine[0]))
        {
            return EgressParse.Fail(EgressRefusal.BadRequest);
        }

        if (lines.Length - 1 > MaxHeaders)
        {
            return EgressParse.Fail(EgressRefusal.BadRequest);
        }

        var headers = new List<KeyValuePair<string, string>>();
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || !IsToken(line[..colon]) || line.Contains('\n') || line.Contains('\r'))
            {
                return EgressParse.Fail(EgressRefusal.BadRequest);
            }

            headers.Add(new(line[..colon], line[(colon + 1)..].Trim(' ', '\t')));
        }

        string? Header(string name) => headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
        int Count(string name) => headers.Count(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase));

        if (Count("Upgrade") > 0 || Count("Transfer-Encoding") > 0 || Count("Host") > 1 || Count("Content-Length") > 1)
        {
            return EgressParse.Fail(EgressRefusal.BadRequest);
        }

        var method = requestLine[0];
        var target = requestLine[1];
        string authority;
        var pathAndQuery = "/";
        var defaultPort = 80;

        if (method == "CONNECT")
        {
            authority = target;
            defaultPort = -1;
        }
        else
        {
            const string Scheme = "http://";
            if (!target.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
            {
                return EgressParse.Fail(EgressRefusal.BadRequest);
            }

            var rest = target[Scheme.Length..];
            var end = rest.IndexOfAny(['/', '?', '#']);
            authority = end < 0 ? rest : rest[..end];
            pathAndQuery = end < 0 ? "/" : rest[end..];
            if (pathAndQuery.StartsWith('?'))
            {
                pathAndQuery = "/" + pathAndQuery;
            }

            if (pathAndQuery.Contains('#'))
            {
                return EgressParse.Fail(EgressRefusal.BadRequest);
            }
        }

        if (authority.Contains('@'))
        {
            // AC-8: credentials in the URL are refused like a host off the list (403), never forwarded.
            return EgressParse.Fail(EgressRefusal.UserInfo);
        }

        if (!SplitAuthority(authority, defaultPort, out var rawHost, out var port))
        {
            return EgressParse.Fail(EgressRefusal.BadRequest);
        }

        var host = EgressHost.Normalize(rawHost, out var numeric);
        if (host is null)
        {
            return EgressParse.Fail(numeric ? EgressRefusal.AddressNotAllowed : EgressRefusal.BadRequest);
        }

        long contentLength = 0;
        if (method != "CONNECT")
        {
            var hostHeader = Header("Host");
            var normalized = port == 80 ? host : $"{host}:{port.ToString(CultureInfo.InvariantCulture)}";
            if (hostHeader is not null && !hostHeader.Equals(authority, StringComparison.OrdinalIgnoreCase)
                && !hostHeader.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                return EgressParse.Fail(EgressRefusal.HostMismatch);
            }

            var length = Header("Content-Length");
            if (length is not null && !long.TryParse(length, NumberStyles.None, CultureInfo.InvariantCulture, out contentLength))
            {
                return EgressParse.Fail(EgressRefusal.BadRequest);
            }
        }

        var connectionTokens = (Header("Connection") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var forwarded = headers
            .Where(h => !HopByHop.Contains(h.Key) && !h.Key.StartsWith("Proxy-", StringComparison.OrdinalIgnoreCase)
                        && !connectionTokens.Contains(h.Key, StringComparer.OrdinalIgnoreCase))
            .ToList();

        return EgressParse.Ok(new EgressRequest
        {
            IsConnect = method == "CONNECT",
            Method = method,
            Host = host,
            Port = port,
            PathAndQuery = pathAndQuery,
            Version = requestLine[2],
            Headers = forwarded,
            ContentLength = contentLength,
        });
    }

    private static bool SplitAuthority(string authority, int defaultPort, out string host, out int port)
    {
        host = "";
        port = defaultPort;
        if (authority.Length == 0)
        {
            return false;
        }

        string? portText = null;
        if (authority[0] == '[')
        {
            var close = authority.IndexOf(']', StringComparison.Ordinal);
            if (close < 0)
            {
                return false;
            }

            host = authority[..(close + 1)];
            var after = authority[(close + 1)..];
            if (after.Length > 0)
            {
                if (after[0] != ':')
                {
                    return false;
                }

                portText = after[1..];
            }
        }
        else
        {
            var colon = authority.LastIndexOf(':');
            if (colon >= 0)
            {
                host = authority[..colon];
                portText = authority[(colon + 1)..];
            }
            else
            {
                host = authority;
            }
        }

        if (portText is not null)
        {
            if (portText.Length is 0 or > 5 || (portText.Length > 1 && portText[0] == '0')
                || !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535)
            {
                return false;
            }
        }

        return port > 0 && host.Length > 0;
    }

    private static bool IsToken(string text) =>
        text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c));
}

/// <summary>Why the proxy refused a request; the reason goes into <c>Orvano-Egress-Denied</c> and the log.</summary>
internal enum EgressRefusal
{
    None,
    BadRequest,
    HostMismatch,
    UserInfo,
    HostNotAllowed,
    PortNotAllowed,
    AddressNotAllowed,
    PathNotAllowed,
    NotRegistered,
    Busy,
}

internal readonly record struct EgressParse(EgressRequest? Request, EgressRefusal Refusal)
{
    public static EgressParse Ok(EgressRequest request) => new(request, EgressRefusal.None);

    public static EgressParse Fail(EgressRefusal refusal) => new(null, refusal);
}
