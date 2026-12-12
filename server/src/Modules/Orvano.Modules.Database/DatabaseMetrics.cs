using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Orvano.Modules.Database;

/// <summary>The instruments on the <c>Orvano.Database</c> meter (spec 0028, "Observability"; spec 0032 adds the row requests, spec 0038 the server transactions). Dry runs of a migration are never counted.</summary>
internal sealed class DatabaseMetrics
{
    public const string MeterName = "Orvano.Database";

    private readonly Counter<long> _migrations;
    private readonly Counter<long> _agentAppliesQueued;
    private readonly Histogram<double> _duration;
    private readonly Counter<long> _rowRequests;
    private readonly Histogram<double> _rowDuration;
    private readonly Counter<long> _transactions;
    private readonly Histogram<double> _transactionDuration;
    private readonly Histogram<long> _transactionSteps;
    private readonly Counter<long> _sqlRuns;
    private readonly Histogram<double> _sqlDuration;

    public DatabaseMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _migrations = meter.CreateCounter<long>("orvano.db.migrations", description: "Migrations by outcome: planned, applied, failed, stale, discarded or trimmed.");
        _agentAppliesQueued = meter.CreateCounter<long>("orvano.db.agent_applies_queued", description: "Agent applies that wait for a person's approval, by reason: destructive or rules (spec 0061).");
        _duration = meter.CreateHistogram<double>("orvano.db.migration.duration", unit: "s", description: "Time of one apply's statements, by outcome.");
        _rowRequests = meter.CreateCounter<long>("orvano.db.rows.requests", description: "Rows API requests by operation, access (rules or bypass) and outcome (spec 0032).");
        _rowDuration = meter.CreateHistogram<double>("orvano.db.rows.duration", unit: "s", description: "Time of one Rows API request, by operation, access and outcome.");
        _transactions = meter.CreateCounter<long>("orvano.db.transactions.requests", description: "Server transactions by access (rules or bypass) and outcome (spec 0038).");
        _transactionDuration = meter.CreateHistogram<double>("orvano.db.transactions.duration", unit: "s", description: "Time of one server transaction, by access and outcome.");
        _transactionSteps = meter.CreateHistogram<long>("orvano.db.transactions.steps", unit: "{step}", description: "Steps per committed server transaction.");
        _sqlRuns = meter.CreateCounter<long>("orvano.db.sql.runs", description: "SQL console queries by outcome: ok, not_a_query, read_only, timeout, failed, cancelled, busy or unavailable (spec 0039).");
        _sqlDuration = meter.CreateHistogram<double>("orvano.db.sql.duration", unit: "ms", description: "Time of one SQL console query's FETCH, by outcome.");
    }

    public void AgentApplyQueued(string reason) => _agentAppliesQueued.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void Counted(string outcome, long count = 1) => _migrations.Add(count, new KeyValuePair<string, object?>("outcome", outcome));

    public void RowRequest(string operation, string access, string outcome, TimeSpan duration)
    {
        var tags = new TagList { { "operation", operation }, { "access", access }, { "outcome", outcome } };
        _rowRequests.Add(1, tags);
        _rowDuration.Record(duration.TotalSeconds, tags);
    }

    public void Transaction(string access, string outcome, TimeSpan duration, int? committedSteps)
    {
        var tags = new TagList { { "access", access }, { "outcome", outcome } };
        _transactions.Add(1, tags);
        _transactionDuration.Record(duration.TotalSeconds, tags);
        if (committedSteps is { } steps)
        {
            _transactionSteps.Record(steps);
        }
    }

    public void SqlRan(string outcome, long durationMs)
    {
        var tag = new KeyValuePair<string, object?>("outcome", outcome);
        _sqlRuns.Add(1, tag);
        _sqlDuration.Record(durationMs, tag);
    }

    public void Ran(string outcome, TimeSpan duration) => _duration.Record(duration.TotalSeconds, new KeyValuePair<string, object?>("outcome", outcome));
}
