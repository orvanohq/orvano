using Orvano.Wire.Errors;

namespace Orvano.Modules.Logs;

/// <summary>The tenant log stream's own codes (spec 0065, AC-7).</summary>
internal static class LogsErrors
{
    private const string Docs = "/docs/start/logs/";

    public static readonly ErrorDefinition RangeTooWide = new("logs.range_too_wide", 422, "That time range is too wide",
        "A log search reads at most Logs:Search:MaxRange (24 hours by default) between since and until, unless it names a request_id.",
        "Narrow since and until, or search by request_id.",
        Docs);

    public static readonly ErrorDefinition SearchTooBroad = new("logs.search_too_broad", 422, "That search took too long",
        "The search ran past Logs:Search:Timeout and was stopped.",
        "Narrow the time range, or add a filter such as service, level, function or request_id.",
        Docs);

    public static readonly ErrorDefinition Busy = new("logs.busy", 503, "Too many log searches are running",
        "This server already runs Logs:Search:MaxConcurrent log searches.",
        "Try again in a second.",
        Docs);

    public static readonly ErrorDefinition RequestNotFound = new("logs.request_not_found", 404, "Request not found in the logs",
        "The project's log stream holds no entry with that request ID within Logs:Retention (spec 0067, log.explain).",
        "Check the request ID (it starts with req_). Logs keep requests for the retention period, and a request refused before it reached a project is not logged.",
        Docs);

    public static readonly IReadOnlyList<ErrorDefinition> All = [RangeTooWide, SearchTooBroad, Busy, RequestNotFound];
}
