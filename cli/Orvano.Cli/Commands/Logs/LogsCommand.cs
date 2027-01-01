using System.CommandLine;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Commands.Functions;
using Orvano.Cli.Core;
using Orvano.Cli.Core.Operations;

namespace Orvano.Cli.Commands.Logs;

/// <summary>
/// <c>orvano logs</c> (spec 0065, spec 0070 AC-20, AC-21): one page of the project's log stream, oldest first, or
/// <c>--follow</c>, which keeps polling with an overlap and prints each entry once.
/// </summary>
internal static partial class LogsCommand
{
    public const int DefaultLimit = 100;
    public const int MaxSearch = 200;

    /// <summary>How often <c>--follow</c> asks for new entries.</summary>
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);

    /// <summary>How far before the newest printed entry each poll starts: entries from several processes flush out of order.</summary>
    public static readonly TimeSpan Overlap = TimeSpan.FromSeconds(15);

    /// <summary>The longest wait <c>--follow</c> takes when the server names one.</summary>
    public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(60);

    /// <summary>The longest wait <c>--follow</c> takes when the server names none.</summary>
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private sealed record Filters(string? Service, string? Level, string? RequestId, string? Function, DateTimeOffset? Since, DateTimeOffset? Until, string? Search);

    public static Command Create(CliHost host)
    {
        var follow = new Option<bool>("--follow", "-f") { Description = "Keep printing new entries until you stop it with Ctrl+C." };
        var service = new Option<string?>("--service") { Description = "Only this service: api, functions, logs or sites." };
        service.AcceptOnlyFromAmong("api", "functions", "logs", "sites");
        var level = new Option<string?>("--level") { Description = "Only this level and above: debug, info, warn or error." };
        level.AcceptOnlyFromAmong("debug", "info", "warn", "error");
        var requestId = new Option<string?>("--request-id") { Description = "Only the entries of one request (req_...)." };
        var function = new Option<string?>("--function") { Description = "Only the entries of one function, by name or ID (fnc_...)." };
        var since = new Option<string?>("--since") { Description = "From this time (RFC 3339 with an offset) or age (such as 15m, 2h or 1d)." };
        var until = new Option<string?>("--until") { Description = "Up to this time or age. Not with --follow." };
        var search = new Option<string?>("--search") { Description = "Only entries whose message holds this text (1 to 200 characters)." };
        var limit = new Option<int?>("--limit") { Description = "How many entries, 1 to 200 (100 when left out)." };
        var command = new Command("logs", "Read the project's log stream: API requests, function runs and log searches.")
        {
            follow, service, level, requestId, function, since, until, search, limit,
        };
        command.SetAction(Cli.Action(host, (context, parse, cancellationToken) =>
        {
            var now = context.Host.Time.GetUtcNow();
            var text = parse.GetValue(search);
            if (text is { Length: 0 or > MaxSearch })
            {
                throw CliErrors.Usage($"--search must be 1 to {MaxSearch} characters.");
            }

            var size = parse.GetValue(limit) ?? DefaultLimit;
            if (size is < 1 or > OperationCommand.AllPageSize)
            {
                throw CliErrors.Usage("--limit must be 1 to 200.");
            }

            var following = parse.GetValue(follow);
            if (following && parse.GetValue(until) is not null)
            {
                throw CliErrors.Usage("--follow reads new entries as they come, so it takes no --until.");
            }

            var filters = new Filters(parse.GetValue(service), parse.GetValue(level), parse.GetValue(requestId), parse.GetValue(function),
                Time("--since", parse.GetValue(since), now), Time("--until", parse.GetValue(until), now), text);
            return RunAsync(context, filters, size, following, cancellationToken);
        }));
        return command;
    }

    /// <summary>A time or an age (<c>15m</c>) as an instant; anything else is a usage error.</summary>
    public static DateTimeOffset? Time(string flag, string? value, DateTimeOffset now)
    {
        if (value is null)
        {
            return null;
        }

        if (AgePattern().Match(value) is { Success: true } age)
        {
            var amount = long.Parse(age.Groups[1].Value, CultureInfo.InvariantCulture);
            var seconds = age.Groups[2].Value switch
            {
                "s" => amount,
                "m" => amount * 60,
                "h" => amount * 3600,
                _ => amount * 86400,
            };
            if (seconds > (now - DateTimeOffset.MinValue).TotalSeconds)
            {
                throw CliErrors.Usage($"{flag} {value} is before the first time there is.", "Give an age such as 15m, 2h or 1d.");
            }

            return now.AddSeconds(-seconds);
        }

        if (OffsetPattern().IsMatch(value) && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            return time;
        }

        throw CliErrors.Usage($"{flag} {value} is neither a time nor an age.", "Give a time with an offset, such as 2026-12-13T09:00:00Z, or an age such as 15m, 2h or 1d.");
    }

    private static async Task RunAsync(CliContext context, Filters filters, int limit, bool follow, CancellationToken cancellationToken)
    {
        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        if (filters.Function is { } function && !function.StartsWith("fnc_", StringComparison.Ordinal))
        {
            var found = await GetAsync(api, project, $"/v1/functions/{Uri.EscapeDataString(function)}", DbCommands.InProject(project), cancellationToken).ConfigureAwait(false);
            filters = filters with { Function = found.Body["id"]?.GetValue<string>() };
        }

        var first = await GetAsync(api, project, "/v1/logs?" + Query(filters, filters.Since, "desc", limit, null), DbCommands.InProject(project), cancellationToken)
            .ConfigureAwait(false);
        var entries = (first.Body["data"] as JsonArray ?? []).OfType<JsonObject>().Reverse().ToList();
        if (!follow)
        {
            var data = new JsonArray([.. entries.Select(e => (JsonNode)e.DeepClone())]);
            context.Output.Result(new JsonObject
            {
                ["project"] = new JsonObject { ["id"] = project.Id, ["name"] = project.Name },
                ["data"] = data,
                ["more"] = first.Body["next_cursor"] is JsonValue,
            }, output =>
            {
                if (entries.Count == 0)
                {
                    output.WriteLine("No log entries match.");
                }

                foreach (var entry in entries)
                {
                    output.WriteLine(Line(entry));
                }
            });
            return;
        }

        // What the first page left out stays out: entries before --since, and the older ones past --limit.
        var floor = first.Body["next_cursor"] is JsonValue && entries.Count > 0 ? At(entries[0]) : filters.Since;
        var follower = new LogFollower(context, entries.Count > 0 ? At(entries[^1]) : first.Date ?? context.Host.Time.GetUtcNow(), floor);
        follower.Print(entries);
        await follower.RunAsync((from, cursor) => GetAsync(api, project, "/v1/logs?" + Query(filters, from, "asc", OperationCommand.AllPageSize, cursor),
            DbCommands.InProject(project) with { Retry = false }, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One answer of <c>log.list</c>: the body and the server's <c>Date</c>.</summary>
    internal sealed record LogAnswer(JsonObject Body, DateTimeOffset? Date);

    private static async Task<LogAnswer> GetAsync(ApiClient api, ProjectRef project, string path, CallOptions options, CancellationToken cancellationToken)
    {
        LogAnswer? answer = null;
        await DbCommands.InProjectAsync(project, async () =>
        {
            var raw = await api.RawAsync(HttpMethod.Get, path, null, options, cancellationToken).ConfigureAwait(false);
            var date = raw.Header("Date") is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : (DateTimeOffset?)null;
            answer = new LogAnswer(OperationOutput.ParseObject(raw, api.BaseUrl), date);
        }).ConfigureAwait(false);
        return answer!;
    }

    private static string Query(Filters filters, DateTimeOffset? since, string order, int limit, string? cursor)
    {
        var pairs = new List<string>();
        void Add(string name, string? value)
        {
            if (value is not null)
            {
                pairs.Add(name + "=" + Uri.EscapeDataString(value));
            }
        }

        Add("since", since is { } from ? Format(from) : null);
        Add("until", filters.Until is { } to ? Format(to) : null);
        Add("service", filters.Service);
        Add("level", filters.Level);
        Add("request_id", filters.RequestId);
        Add("function", filters.Function);
        Add("q", filters.Search);
        Add("order", order);
        Add("limit", limit.ToString(CultureInfo.InvariantCulture));
        Add("cursor", cursor);
        return string.Join('&', pairs);
    }

    /// <summary>An instant as the API takes it: UTC with milliseconds.</summary>
    public static string Format(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>An entry's <c>at</c>.</summary>
    public static DateTimeOffset At(JsonObject entry) =>
        entry["at"] is JsonValue value && DateTimeOffset.TryParse(value.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : DateTimeOffset.MinValue;

    /// <summary>
    /// One entry as a text line: time, level, service and message; then method, route, status and duration for an API
    /// request whose message does not already start with its method and route; then the request ID.
    /// </summary>
    public static string Line(JsonObject entry)
    {
        var line = new StringBuilder();
        line.Append(Format(At(entry))).Append(' ').Append(Text(entry["level"]).ToUpperInvariant()).Append(' ').Append(Text(entry["service"])).Append(' ')
            .Append(Text(entry["message"]));
        if (entry["method"] is JsonValue && entry["route"] is JsonValue
            && !Text(entry["message"]).StartsWith(Text(entry["method"]) + " " + Text(entry["route"]), StringComparison.Ordinal))
        {
            line.Append(' ').Append(Text(entry["method"])).Append(' ').Append(Text(entry["route"]));
            if (entry["status"] is JsonValue status)
            {
                line.Append(' ').Append(status.ToJsonString());
            }

            if (entry["duration_ms"] is JsonValue duration)
            {
                line.Append(' ').Append(duration.ToJsonString()).Append("ms");
            }
        }

        if (entry["request_id"] is JsonValue request)
        {
            line.Append(' ').Append(request.GetValue<string>());
        }

        return MigrationChanges.CleanLog(line.ToString().Replace('\n', ' ').Replace('\r', ' '));
    }

    private static string Text(JsonNode? node) => node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : node?.ToJsonString() ?? "-";

    [GeneratedRegex("^([0-9]{1,9})([smhd])\\z", RegexOptions.CultureInvariant)]
    private static partial Regex AgePattern();

    [GeneratedRegex(@"T.*(Z|z|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex OffsetPattern();
}
