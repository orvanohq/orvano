using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Orvano.Modules.Functions;

/// <summary>The <c>Orvano.Functions</c> meter (spec 0055, AC-18; spec 0060, AC-16). Tags never carry a project, a name, log text or a secret.</summary>
internal sealed class FunctionsMetrics
{
    public const string MeterName = "Orvano.Functions";

    private readonly Counter<long> _builds;
    private readonly Histogram<double> _duration;
    private readonly Histogram<double> _queueWait;
    private readonly Counter<long> _invocations;
    private readonly Histogram<double> _invocationDuration;
    private readonly Counter<long> _activated;
    private readonly Counter<long> _calls;
    private readonly Counter<long> _recordFailed;
    private readonly Counter<long> _keysRejected;
    private readonly Counter<long> _pushDeploys;
    private readonly Counter<long> _triggerFirings;
    private readonly Histogram<double> _prepare;

    public FunctionsMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _builds = meter.CreateCounter<long>("orvano.functions.builds", description: "Function builds that ended, by runtime, status and failure reason.");
        _duration = meter.CreateHistogram<double>("orvano.functions.build.duration", unit: "ms", description: "How long a build ran once the executor accepted it.");
        _queueWait = meter.CreateHistogram<double>("orvano.functions.build.queue_wait", unit: "ms", description: "How long a build waited from its upload to the executor accepting it.");
        _invocations = meter.CreateCounter<long>("orvano.functions.invocations", description: "Function invocations, by outcome, and for refusals by reason.");
        _invocationDuration = meter.CreateHistogram<double>("orvano.functions.invocation.duration", unit: "ms",
            description: "How long an invocation took in the executor, cold start included, by outcome.");
        _activated = meter.CreateCounter<long>("orvano.functions.deployments.activated", description: "Deployments that became active.");
        _calls = meter.CreateCounter<long>("orvano.functions.calls", description: "Calls through /fn and function.invoke, by trigger and outcome (spec 0062).");
        _recordFailed = meter.CreateCounter<long>("orvano.functions.runs.record_failed", description: "Run records that could not be written.");
        _triggerFirings = meter.CreateCounter<long>("orvano.functions.trigger_firings",
            description: "Trigger firings, by kind (event or cron) and result: queued, dropped, skipped, depth_exceeded, retried or called (spec 0064).");
        _keysRejected = meter.CreateCounter<long>("orvano.functions.call_keys.rejected", description: "Function keys refused, by reason (invalid or expired).");
        _pushDeploys = meter.CreateCounter<long>("orvano.functions.push_deploys",
            description: "Push outcomes for linked functions, by outcome: queued, skipped, superseded, link_changed, duplicate_commit, failed (spec 0066).");
        _prepare = meter.CreateHistogram<double>("orvano.functions.invocation.prepare.duration", unit: "ms",
            description: "How long reading a function, its deployment and its secrets, and opening them, took before a call.");
    }

    /// <summary>A push outcome for one link (spec 0066, AC-18).</summary>
    public void PushDeploy(string outcome) => _pushDeploys.Add(1, new TagList { { "outcome", outcome } });

    /// <summary>An invocation the executor answered (spec 0060, AC-16).</summary>
    public void Invoked(string outcome, long durationMs)
    {
        _invocations.Add(1, new TagList { { "outcome", outcome } });
        _invocationDuration.Record(Math.Max(0, durationMs), new TagList { { "outcome", outcome } });
    }

    /// <summary>An invocation refused before or by the executor.</summary>
    public void InvokeRefused(string reason) => _invocations.Add(1, new TagList { { "outcome", "refused" }, { "reason", reason } });

    /// <summary>A deployment became active.</summary>
    public void DeploymentActivated() => _activated.Add(1);

    public void Called(string trigger, string outcome) => _calls.Add(1, new TagList { { "trigger", trigger }, { "outcome", outcome } });

    public void RunRecordFailed() => _recordFailed.Add(1);

    /// <summary>A trigger firing's step (spec 0064, AC-20).</summary>
    public void TriggerFiring(string kind, string result) => _triggerFirings.Add(1, new TagList { { "kind", kind }, { "result", result } });

    public void KeyRejected(string reason) => _keysRejected.Add(1, new TagList { { "reason", reason } });

    public void Prepared(TimeSpan elapsed) => _prepare.Record(elapsed.TotalMilliseconds);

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
