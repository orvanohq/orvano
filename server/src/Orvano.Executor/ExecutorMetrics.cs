using System.Diagnostics.Metrics;
using Orvano.Executor.Sandbox;

namespace Orvano.Executor;

/// <summary>The executor's meter (spec 0053, AC-14). Tags carry outcomes and reasons, never IDs or values.</summary>
internal sealed class ExecutorMetrics
{
    public const string MeterName = "Orvano.Executor";

    private readonly Counter<long> _invocations;
    private readonly Histogram<double> _invocationDuration;
    private readonly Counter<long> _builds;
    private readonly Counter<long> _egressAllowed;
    private readonly Counter<long> _egressDenied;
    private readonly Counter<long> _logLinesDropped;
    private readonly Counter<long> _siteRequests;
    private readonly Histogram<double> _siteRequestDuration;

    public ExecutorMetrics(IMeterFactory meterFactory, RunPool pool)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _invocations = meter.CreateCounter<long>("orvano.executor.invocations", description: "Invocations by outcome.");
        _invocationDuration = meter.CreateHistogram<double>("orvano.executor.invocation.duration", unit: "ms",
            description: "Invocation wall time, cold start included.");
        _builds = meter.CreateCounter<long>("orvano.executor.builds", description: "Builds by result.");
        _egressAllowed = meter.CreateCounter<long>("orvano.executor.egress.allowed", description: "Egress connections the proxy opened.");
        _egressDenied = meter.CreateCounter<long>("orvano.executor.egress.denied", description: "Egress requests the proxy refused, by reason.");
        _logLinesDropped = meter.CreateCounter<long>("orvano.executor.invocation.log_lines_dropped",
            description: "Log lines of calls past the per call caps (spec 0062, AC-12).");
        _siteRequests = meter.CreateCounter<long>("orvano.executor.site_requests", description: "Site requests by outcome.");
        _siteRequestDuration = meter.CreateHistogram<double>("orvano.executor.site_request.duration", unit: "ms",
            description: "Site request wall time, from admission to the body's end.");
        meter.CreateObservableGauge("orvano.executor.containers", () =>
        {
            var (warm, busy) = pool.Counts();
            return new[]
            {
                new Measurement<int>(warm, new KeyValuePair<string, object?>("state", "warm")),
                new Measurement<int>(busy, new KeyValuePair<string, object?>("state", "busy")),
            };
        }, description: "Run containers by state.");
    }

    public void LogLinesDropped(int count)
    {
        if (count > 0)
        {
            _logLinesDropped.Add(count);
        }
    }

    public void Invocation(string outcome, bool coldStart, double milliseconds)
    {
        _invocations.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        _invocationDuration.Record(milliseconds, new KeyValuePair<string, object?>("outcome", outcome),
            new KeyValuePair<string, object?>("cold_start", coldStart));
    }

    public void SiteRequest(string outcome, bool coldStart, double milliseconds)
    {
        _siteRequests.Add(1, new KeyValuePair<string, object?>("outcome", outcome));
        _siteRequestDuration.Record(milliseconds, new KeyValuePair<string, object?>("outcome", outcome),
            new KeyValuePair<string, object?>("cold_start", coldStart));
    }

    public void Build(string result) => _builds.Add(1, new KeyValuePair<string, object?>("result", result));

    public void EgressAllowed() => _egressAllowed.Add(1);

    public void EgressDenied(string reason) => _egressDenied.Add(1, new KeyValuePair<string, object?>("reason", reason));
}
