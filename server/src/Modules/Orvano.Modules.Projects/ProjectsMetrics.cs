using System.Diagnostics.Metrics;

namespace Orvano.Modules.Projects;

/// <summary>The instruments on the <c>Orvano.Projects</c> meter (spec 0012, "Observability"). Dry runs are never counted.</summary>
internal sealed class ProjectsMetrics
{
    public const string MeterName = "Orvano.Projects";

    private readonly Counter<long> _created;
    private readonly Counter<long> _deleted;
    private readonly Histogram<double> _deleteDuration;
    private readonly Counter<long> _corsRefused;
    private readonly Counter<long> _keysCreated;
    private readonly Counter<long> _keysRevoked;
    private readonly Counter<long> _keysRejected;

    public ProjectsMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _created = meter.CreateCounter<long>("orvano.projects.created", description: "Projects created.");
        _deleted = meter.CreateCounter<long>("orvano.projects.deleted", description: "Projects deleted.");
        _deleteDuration = meter.CreateHistogram<double>("orvano.projects.delete.duration", unit: "s", description: "Time to delete one project, by outcome.");
        _keysCreated = meter.CreateCounter<long>("orvano.api_keys.created", description: "API keys created, by whether a roll made them (spec 0013).");
        _keysRevoked = meter.CreateCounter<long>("orvano.api_keys.revoked", description: "API keys revoked (spec 0013).");
        _keysRejected = meter.CreateCounter<long>("orvano.api_keys.rejected", description: "Requests whose API key was refused, by reason: invalid, revoked, expired or limited (spec 0013).");
        _corsRefused = meter.CreateCounter<long>("orvano.cors.refused", description: "Requests with an Origin on a client endpoint that got no allow header, by whether they were preflights.");
    }

    public void Created() => _created.Add(1);

    public void Deleted() => _deleted.Add(1);

    /// <summary>Records one delete: <c>deleted</c>, <c>busy</c> or <c>failed</c>.</summary>
    public void DeleteDuration(string outcome, TimeSpan elapsed) =>
        _deleteDuration.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("outcome", outcome));

    public void ApiKeyCreated(bool rolled) => _keysCreated.Add(1, new KeyValuePair<string, object?>("rolled", rolled ? "true" : "false"));

    public void ApiKeyRevoked() => _keysRevoked.Add(1);

    /// <summary>Counts one refused key: <c>invalid</c>, <c>revoked</c>, <c>expired</c> or <c>limited</c>.</summary>
    public void ApiKeyRejected(string reason) => _keysRejected.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void CorsRefused(bool preflight) =>
        _corsRefused.Add(1, new KeyValuePair<string, object?>("preflight", preflight ? "true" : "false"));
}
