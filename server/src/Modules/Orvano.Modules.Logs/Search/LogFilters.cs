using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Logs.Search;

/// <summary>
/// The filters of <c>GET /v1/logs</c> (spec 0065, AC-6). It binds itself from the raw query string, checks every
/// parameter, and throws one <c>request.validation_failed</c> carrying every field error. <c>limit</c> and
/// <c>cursor</c> belong to the page request.
/// </summary>
internal sealed partial class LogFilters
{
    public const string SinceName = "since";
    public const string UntilName = "until";
    public const string ServiceName = "service";
    public const string LevelName = "level";
    public const string RequestIdName = "request_id";
    public const string FunctionName = "function";
    public const string QueryName = "q";
    public const string OrderName = "order";

    public const int MaxQueryLength = 200;

    public static readonly IReadOnlyList<string> Names = [SinceName, UntilName, ServiceName, LevelName, RequestIdName, FunctionName, QueryName, OrderName];

    public static readonly IReadOnlyList<string> Services = ["api", "functions", "logs", "sites"];

    public static readonly IReadOnlyList<string> Levels = ["debug", "info", "warn", "error"];

    public static readonly IReadOnlyList<string> Orders = ["desc", "asc"];

    public DateTimeOffset? Since { get; private init; }

    public DateTimeOffset? Until { get; private init; }

    public string? Service { get; private init; }

    /// <summary>The levels to answer: the one asked for and those above it.</summary>
    public IReadOnlyList<string>? LevelSet { get; private init; }

    public RequestId? RequestId { get; private init; }

    public FunctionId? FunctionId { get; private init; }

    public string? Query { get; private init; }

    public bool Ascending { get; private init; }

    public static ValueTask<LogFilters?> BindAsync(HttpContext context, ParameterInfo parameter)
    {
        ArgumentNullException.ThrowIfNull(context);
        return ValueTask.FromResult<LogFilters?>(Parse(context.Request.Query));
    }

    internal static LogFilters Parse(IQueryCollection query)
    {
        var errors = new List<FieldError>();
        var raw = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in Names)
        {
            if (!query.TryGetValue(name, out var values))
            {
                continue;
            }

            if (values.Count != 1)
            {
                errors.Add(Error(name, "invalid", $"{name} may be sent only once."));
                continue;
            }

            raw[name] = values[0] ?? "";
        }

        var since = Time(raw, SinceName, errors);
        var until = Time(raw, UntilName, errors);
        if (since is { } start && until is { } end && start > end)
        {
            errors.Add(Error(SinceName, "invalid_value", "since must not be later than until."));
        }

        var service = OneOf(raw, ServiceName, Services, errors);
        var level = OneOf(raw, LevelName, Levels, errors);
        var order = OneOf(raw, OrderName, Orders, errors);

        RequestId? requestId = null;
        if (raw.TryGetValue(RequestIdName, out var requestText))
        {
            if (OrvanoId.TryParse<RequestId>(requestText, out var parsed, out _))
            {
                requestId = parsed;
            }
            else
            {
                errors.Add(Error(RequestIdName, "invalid_format", "request_id is a request ID (req_...)."));
            }
        }

        FunctionId? functionId = null;
        if (raw.TryGetValue(FunctionName, out var functionText))
        {
            if (OrvanoId.TryParse<FunctionId>(functionText, out var parsed, out _))
            {
                functionId = parsed;
            }
            else
            {
                errors.Add(Error(FunctionName, "invalid_format", "function is a function ID (fnc_...)."));
            }
        }

        string? text = null;
        if (raw.TryGetValue(QueryName, out var queryText))
        {
            if (queryText.Length is < 1 or > MaxQueryLength || queryText.Contains('\0', StringComparison.Ordinal))
            {
                errors.Add(Error(QueryName, "invalid_value", $"q is 1 to {MaxQueryLength} characters."));
            }
            else
            {
                text = queryText;
            }
        }

        if (errors.Count > 0)
        {
            var ordered = errors.OrderBy(e => IndexOf(e.Field)).ToList();
            throw new ApiException(PlatformErrors.ValidationFailed, "One or more filters are not valid. Every failure is in errors.", errors: ordered);
        }

        return new LogFilters
        {
            Since = since,
            Until = until,
            Service = service,
            LevelSet = level is null ? null : [.. Levels.SkipWhile(l => l != level)],
            RequestId = requestId,
            FunctionId = functionId,
            Query = text,
            Ascending = order == "asc",
        };
    }

    /// <summary>The <c>ILIKE</c> pattern for <see cref="Query"/>: <c>%</c>, <c>_</c> and <c>\</c> matched literally.</summary>
    public static string LikePattern(string text) =>
        "%" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";

    private static string? OneOf(Dictionary<string, string> raw, string name, IReadOnlyList<string> allowed, List<FieldError> errors)
    {
        if (!raw.TryGetValue(name, out var text))
        {
            return null;
        }

        if (allowed.Contains(text, StringComparer.Ordinal))
        {
            return text;
        }

        errors.Add(Error(name, "invalid_value", $"{name} is one of {string.Join(", ", allowed)}."));
        return null;
    }

    private static DateTimeOffset? Time(Dictionary<string, string> raw, string name, List<FieldError> errors)
    {
        if (!raw.TryGetValue(name, out var text))
        {
            return null;
        }

        if (Rfc3339().IsMatch(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time))
        {
            // No entry is older, and a default range taken off an earlier time could leave the calendar.
            if (time >= DateTimeOffset.UnixEpoch)
            {
                return time.ToUniversalTime();
            }

            errors.Add(Error(name, "invalid_value", $"{name} is not before 1970."));
            return null;
        }

        errors.Add(Error(name, "invalid_format", $"{name} is an RFC 3339 time with an offset and at most six fraction digits, such as 2026-12-01T09:30:00Z."));
        return null;
    }

    private static int IndexOf(string field)
    {
        for (var i = 0; i < Names.Count; i++)
        {
            if (Names[i] == field)
            {
                return i;
            }
        }

        return Names.Count;
    }

    private static FieldError Error(string field, string code, string detail) => new("query", field, code, detail);

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}[Tt][0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,6})?([Zz]|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Rfc3339();
}
