using System.Diagnostics.Metrics;
using Orvano.Contracts;

namespace Orvano.Modules.Logs;

/// <summary>The instruments on the <c>Orvano.Logs</c> meter (spec 0065, AC-13). Never an entry's text.</summary>
internal sealed class LogsMetrics
{
    public const string MeterName = "Orvano.Logs";

    private readonly Counter<long> _written;
    private readonly Counter<long> _dropped;
    private readonly Histogram<double> _flush;
    private readonly Counter<long> _searches;

    public LogsMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        Meter = meterFactory.Create(MeterName);
        _written = Meter.CreateCounter<long>("orvano.logs.entries.written", description: "Tenant log entries stored, by service.");
        _dropped = Meter.CreateCounter<long>("orvano.logs.entries.dropped",
            description: "Tenant log entries dropped, by service and reason (api_limit, guest_limit, functions_limit, day_limit, process_limit, buffer_full, write_failed).");
        _flush = Meter.CreateHistogram<double>("orvano.logs.flush.duration", unit: "s", description: "Time of one flush of the tenant log buffer.");
        _searches = Meter.CreateCounter<long>("orvano.logs.searches", description: "Tenant log searches, by operation (list, explain) and outcome (ok, too_wide, too_broad, not_found, rate_limited, busy).");
    }

    /// <summary>The meter, for the buffer's depth gauge.</summary>
    public Meter Meter { get; }

    public void Written(TenantLogService service, int count) => _written.Add(count, new KeyValuePair<string, object?>("service", ServiceName(service)));

    public void Dropped(TenantLogService service, string reason, long count = 1) =>
        _dropped.Add(count, new KeyValuePair<string, object?>("service", ServiceName(service)), new KeyValuePair<string, object?>("reason", reason));

    public void Flushed(TimeSpan duration) => _flush.Record(duration.TotalSeconds);

    public void Searched(string outcome, string operation = "list") =>
        _searches.Add(1, new KeyValuePair<string, object?>("operation", operation), new KeyValuePair<string, object?>("outcome", outcome));

    public static string ServiceName(TenantLogService service) => service switch
    {
        TenantLogService.Api => "api",
        TenantLogService.Functions => "functions",
        TenantLogService.Sites => "sites",
        _ => "logs",
    };

    public static string LevelName(TenantLogLevel level) => level switch
    {
        TenantLogLevel.Debug => "debug",
        TenantLogLevel.Info => "info",
        TenantLogLevel.Warn => "warn",
        _ => "error",
    };
}

/// <summary>The drop reasons (AC-9, AC-13).</summary>
internal static class DropReasons
{
    public const string ApiLimit = "api_limit";
    public const string GuestLimit = "guest_limit";
    public const string FunctionsLimit = "functions_limit";
    public const string DayLimit = "day_limit";
    public const string ProcessLimit = "process_limit";
    public const string BufferFull = "buffer_full";
    public const string WriteFailed = "write_failed";
}
