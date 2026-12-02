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

    public ProjectsMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _created = meter.CreateCounter<long>("orvano.projects.created", description: "Projects created.");
        _deleted = meter.CreateCounter<long>("orvano.projects.deleted", description: "Projects deleted.");
        _deleteDuration = meter.CreateHistogram<double>("orvano.projects.delete.duration", unit: "s", description: "Time to delete one project, by outcome.");
        _corsRefused = meter.CreateCounter<long>("orvano.cors.refused", description: "Requests with an Origin on a client endpoint that got no allow header, by whether they were preflights.");
    }

    public void Created() => _created.Add(1);

    public void Deleted() => _deleted.Add(1);

    /// <summary>Records one delete: <c>deleted</c>, <c>busy</c> or <c>failed</c>.</summary>
    public void DeleteDuration(string outcome, TimeSpan elapsed) =>
        _deleteDuration.Record(elapsed.TotalSeconds, new KeyValuePair<string, object?>("outcome", outcome));

    public void CorsRefused(bool preflight) =>
        _corsRefused.Add(1, new KeyValuePair<string, object?>("preflight", preflight ? "true" : "false"));
}
