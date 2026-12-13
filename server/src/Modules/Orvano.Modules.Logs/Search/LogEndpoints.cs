using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Logs.Search;

/// <summary>
/// <c>log.list</c>, <c>GET /v1/logs</c> (spec 0065, AC-5, AC-6, AC-7): a project's log stream for its members, viewer
/// and up, bounded by range, rate, a per process cap and a timeout. Reading writes no event and no audit row. No agent
/// mark: feature 76 adds one with <c>get_logs</c>.
/// </summary>
internal static class LogEndpoints
{
    /// <summary>The default range without <c>since</c>.</summary>
    public static readonly TimeSpan DefaultRange = TimeSpan.FromHours(1);

    /// <summary>How much past <c>Logs:Retention</c> a <c>request_id</c> search may reach, for the day a partition outlives it.</summary>
    public static readonly TimeSpan RetentionSlack = TimeSpan.FromDays(1);

    private static readonly IReadOnlyList<QueryParameter> Filters =
    [
        new(LogFilters.SinceName, "Only entries at or after this time (RFC 3339 with an offset). Default: one hour before until, or the retention with request_id.", Format: "date-time"),
        new(LogFilters.UntilName, "Only entries at or before this time (RFC 3339 with an offset). Default: now.", Format: "date-time"),
        new(LogFilters.ServiceName, "Only entries of this service.", Values: LogFilters.Services),
        new(LogFilters.LevelName, "Only entries at this level or above.", Values: LogFilters.Levels),
        new(LogFilters.RequestIdName, "Only entries of this request (req_...). The range may then span the whole retention.", IdPattern(RequestId.Prefix)),
        new(LogFilters.FunctionName, "Only entries of this function (fnc_...).", IdPattern(FunctionId.Prefix)),
        new(LogFilters.QueryName, "Only entries whose message holds this text, any case; % and _ match themselves.", MaxLength: LogFilters.MaxQueryLength),
        new(LogFilters.OrderName, "desc (newest first, the default) or asc.", Values: LogFilters.Orders),
    ];

    public static void Map(RouteGroupBuilder logs)
    {
        logs.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithQueryParameters<LogFilters, RouteHandlerBuilder>(Filters)
            .WithName(TenantLogEntry.SelfOperation)
            .WithSummary("Search the project's log stream: its requests, its functions' output and run ends, newest first, within a bounded time range.")
            .WithErrors(LogsErrors.RangeTooWide, LogsErrors.SearchTooBroad, LogsErrors.Busy);
    }

    private static async Task<Results<Ok<Page<LogEntry>>, ProblemResult>> ListAsync(
        PageRequest page,
        LogFilters filters,
        ITenantContext tenant,
        LogQuery query,
        SearchGate gate,
        IKeyedHash hash,
        IOptions<LogsOptions> options,
        LogsMetrics metrics,
        TimeProvider time,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var project = tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");
        var actor = tenant.Actor;
        var now = time.GetUtcNow();
        var settings = options.Value;

        var after = LogCursor.Read(hash, project, actor, page);
        DateTimeOffset since;
        DateTimeOffset until;
        if (after is { } place)
        {
            (since, until) = (LogCursor.FromMicros(place.Since), LogCursor.FromMicros(place.Until));
        }
        else
        {
            until = filters.Until ?? now;
            since = filters.Since ?? (filters.RequestId is null ? until - DefaultRange : until - settings.Retention);
            if (since > until)
            {
                throw new ApiException(PlatformErrors.ValidationFailed, "One or more filters are not valid. Every failure is in errors.",
                    errors: [new FieldError("query", LogFilters.SinceName, "invalid_value", "since must not be later than until.")]);
            }
        }

        var widest = filters.RequestId is null ? settings.Search.MaxRange : settings.Retention + RetentionSlack;
        if (until - since > widest)
        {
            metrics.Searched("too_wide");
            return LogsErrors.RangeTooWide.Problem(
                $"A search reads at most {Describe(widest)} between since and until{(filters.RequestId is null ? " without request_id" : "")}.");
        }

        if (gate.Count(project, actor, now) is { } wait)
        {
            metrics.Searched("rate_limited");
            context.Response.Headers.RetryAfter = wait.ToString(CultureInfo.InvariantCulture);
            return PlatformErrors.RateLimitExceeded.Problem($"You may search this project's logs {settings.Search.PerMinute} times a minute.",
                "Wait for the time Retry-After names.");
        }

        using var slot = gate.TryEnter();
        if (slot is null)
        {
            metrics.Searched("busy");
            context.Response.Headers.RetryAfter = "1";
            return LogsErrors.Busy.Problem("This server is running the most log searches it allows at once.");
        }

        IReadOnlyList<LogRow> rows;
        try
        {
            rows = await query.ListAsync(new LogSearch(project, filters, since, until, after, page.Limit), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            metrics.Searched("too_broad");
            return LogsErrors.SearchTooBroad.Problem($"The search ran past {Describe(settings.Search.Timeout)}.");
        }

        metrics.Searched("ok");
        var (sinceMicros, untilMicros) = (LogCursor.Micros(since), LogCursor.Micros(until));
        var answer = page.ToPage(rows, r => LogCursor.Keys(hash, project, actor, new LogPlace(r.AtMicros, r.Seq, sinceMicros, untilMicros)));
        return TypedResults.Ok(new Page<LogEntry>([.. answer.Data.Select(r => r.Entry)], answer.NextCursor));
    }

    private static string IdPattern(string prefix) => $"^{prefix}_[0-9a-hjkmnp-tv-z]{{{OrvanoId.SuffixLength}}}$";

    private static string Describe(TimeSpan span) =>
        span.TotalHours >= 1 && span.Ticks % TimeSpan.TicksPerHour == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{span.TotalHours:0} hours")
            : string.Create(CultureInfo.InvariantCulture, $"{span.TotalSeconds:0} seconds");
}
