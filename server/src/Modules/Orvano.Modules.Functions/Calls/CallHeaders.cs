using System.Globalization;
using System.Net;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Calls;

/// <summary>
/// The request headers a function receives (spec 0062, AC-5): the caller's, less what Orvano removes, plus the context
/// headers Orvano sets. Pure.
/// </summary>
internal static class CallHeaders
{
    public const string Run = "Orvano-Run";
    public const string RequestId = "Orvano-Request-Id";
    public const string Trigger = "Orvano-Trigger";
    public const string Caller = "Orvano-Caller";
    public const string CallerId = "Orvano-Caller-Id";
    public const string UserId = "Orvano-User-Id";
    public const string UserLabels = "Orvano-User-Labels";
    public const string UserToken = "Orvano-User-Token";
    public const string ClientIp = "Orvano-Client-Ip";
    public const string Key = "Orvano-Key";

    private static readonly HashSet<string> Removed = new(StringComparer.Ordinal)
    {
        "cookie", "connection", "keep-alive", "te", "trailer", "transfer-encoding", "upgrade", "expect", "host", "content-length", "forwarded",
        "x-real-ip",
    };

    /// <summary>
    /// Whether a caller header is removed before the call; <paramref name="consumedAuthorization"/> when a check owned the
    /// bearer; <paramref name="keepCookie"/> on the function's custom domain, where its own cookies reach it (spec 0083, AC-10).
    /// </summary>
    public static bool IsRemoved(string name, bool consumedAuthorization, ISet<string> connectionNamed, bool keepCookie = false)
    {
        ArgumentNullException.ThrowIfNull(name);
        var lower = name.ToLowerInvariant().Replace('_', '-');
        return lower.StartsWith("orvano-", StringComparison.Ordinal)
            || (Removed.Contains(lower) && !(keepCookie && lower == "cookie"))
            || lower.StartsWith("proxy-", StringComparison.Ordinal)
            || lower.StartsWith("x-forwarded-", StringComparison.Ordinal)
            || (consumedAuthorization && lower == "authorization")
            || connectionNamed.Contains(lower);
    }

    /// <summary>
    /// The caller's headers kept for the function, repeated values joined with <c>, </c>, or the problem when they pass the
    /// caps (AC-2). <paramref name="validate"/> checks names and values (the direct call; Kestrel checks <c>/fn</c>'s).
    /// </summary>
    public static (Dictionary<string, string>? Headers, ProblemResult? Problem) Forwarded(IEnumerable<KeyValuePair<string, IReadOnlyList<string>>> headers,
        bool consumedAuthorization, int maxCount, int maxBytes, bool validate, bool keepCookie = false)
    {
        ArgumentNullException.ThrowIfNull(headers);
        var all = headers.ToList();
        var connectionNamed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, values) in all)
        {
            if (string.Equals(name, "Connection", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var token in values.SelectMany(v => v.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)))
                {
                    connectionNamed.Add(token.ToLowerInvariant());
                }
            }
        }

        var kept = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        var bytes = 0;
        foreach (var (name, values) in all)
        {
            if (validate && !IsToken(name))
            {
                return (null, FunctionsErrors.CallInvalid.Problem("A header name is not an HTTP token."));
            }

            if (IsRemoved(name, consumedAuthorization, connectionNamed, keepCookie))
            {
                continue;
            }

            foreach (var value in values)
            {
                if (validate && value.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0)
                {
                    return (null, FunctionsErrors.CallInvalid.Problem("A header value holds CR, LF or NUL."));
                }

                count++;
                bytes += name.Length + value.Length;
                // Cookie headers join with "; " (RFC 9110 section 5.3 excepts them from the comma rule).
                var separator = string.Equals(name, "Cookie", StringComparison.OrdinalIgnoreCase) ? "; " : ", ";
                kept[name] = kept.TryGetValue(name, out var before) ? before + separator + value : value;
            }
        }

        if (count > maxCount || bytes > maxBytes)
        {
            return (null, FunctionsErrors.HeadersTooLarge.Problem(
                $"The headers passed to the function may number {maxCount} and hold {maxBytes} bytes of names and values."));
        }

        return (kept, null);
    }

    /// <summary>Adds the context headers of AC-5 to <paramref name="headers"/>.</summary>
    public static void AddContext(Dictionary<string, string> headers, RunId run, RequestId requestId, CallTrigger trigger, CallCaller caller,
        IPAddress? clientIp, string key)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(caller);
        headers[Run] = run.ToString();
        headers[RequestId] = requestId.ToString();
        headers[Trigger] = CallTriggers.Name(trigger);
        headers[Caller] = caller.Type;
        if (caller.Id is { } id)
        {
            headers[CallerId] = CallerIdText(caller.Type, id);
        }

        if (caller.UserId is { } userId)
        {
            headers[UserId] = Wire.Ids.UserId.From(userId).ToString();
            headers[UserLabels] = string.Join(',', caller.Labels);
            headers[UserToken] = caller.UserToken!;
        }

        if (clientIp is not null)
        {
            headers[ClientIp] = (clientIp.IsIPv4MappedToIPv6 ? clientIp.MapToIPv4() : clientIp).ToString();
        }

        headers[Key] = key;
    }

    /// <summary>The prefixed ID of the caller (the <c>Actor.Id</c> of AC-5).</summary>
    public static string CallerIdText(string type, Guid id) => type switch
    {
        "user" => Wire.Ids.UserId.From(id).ToString(),
        "api_key" => ApiKeyId.From(id).ToString(),
        "agent" => AgentTokenId.From(id).ToString(),
        "function" => FunctionId.From(id).ToString(),
        "account" => AccountId.From(id).ToString(),
        _ => id.ToString("D", CultureInfo.InvariantCulture),
    };

    /// <summary>Whether <paramref name="text"/> is an HTTP token (RFC 9110 tchar).</summary>
    public static bool IsToken(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var c in text)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c, StringComparison.Ordinal)))
            {
                return false;
            }
        }

        return true;
    }
}
