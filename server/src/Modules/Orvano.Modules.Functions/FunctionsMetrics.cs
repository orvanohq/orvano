using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Orvano.Modules.Functions;

/// <summary>The <c>Orvano.Functions</c> meter (spec 0055, AC-18). Tags never carry a project, a name or log text.</summary>
internal sealed class FunctionsMetrics
{
    public const string MeterName = "Orvano.Functions";

    private readonly Counter<long> _builds;
    private readonly Histogram<double> _duration;
    private readonly Histogram<double> _queueWait;

    public FunctionsMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _builds = meter.CreateCounter<long>("orvano.functions.builds", description: "Function builds that ended, by runtime, status and failure reason.");
        _duration = meter.CreateHistogram<double>("orvano.functions.build.duration", unit: "ms", description: "How long a build ran once the executor accepted it.");
        _queueWait = meter.CreateHistogram<double>("orvano.functions.build.queue_wait", unit: "ms", description: "How long a build waited from its upload to the executor accepting it.");
    }

    public void BuildEnded(string runtime, string status, string? reason, long? durationMs)
    {
        var tags = new TagList { { "runtime", runtime }, { "status", status } };
        if (reason is not null)
        {
            tags.Add("reason", reason);
        }

        _builds.Add(1, tags);
        if (durationMs is { } ms)
        {
            _duration.Record(ms, new TagList { { "runtime", runtime }, { "status", status } });
        }
    }

    public void Accepted(string runtime, TimeSpan waited) =>
        _queueWait.Record(Math.Max(0, waited.TotalMilliseconds), new TagList { { "runtime", runtime } });
}
