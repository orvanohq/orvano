using System.Diagnostics.Metrics;

namespace Orvano.Modules.Sites;

/// <summary>The instruments on the <c>Orvano.Sites</c> meter (spec 0076, "Observability"). Never a path, name or value.</summary>
internal sealed class SitesMetrics
{
    public const string MeterName = "Orvano.Sites";

    private readonly Counter<long> _requests;
    private readonly Counter<long> _deployments;
    private readonly Histogram<long> _uploadBytes;
    private readonly Counter<long> _routeMisses;

    public SitesMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _requests = meter.CreateCounter<long>("orvano.sites.requests", description: "Site requests answered, by environment (production, preview, none) and status class (2xx, 3xx, 4xx, 5xx).");
        _deployments = meter.CreateCounter<long>("orvano.sites.deployments", description: "Deployment uploads, by result (created, refused, too_large, failed).");
        _uploadBytes = meter.CreateHistogram<long>("orvano.sites.upload.bytes", unit: "By", description: "New bytes stored by one deployment upload.");
        _routeMisses = meter.CreateCounter<long>("orvano.sites.route_cache.misses", description: "Route lookups that went to the database.");
    }

    public void Request(string environment, int status) =>
        _requests.Add(1, new KeyValuePair<string, object?>("environment", environment), new KeyValuePair<string, object?>("status_class", $"{status / 100}xx"));

    public void Deployment(string result) => _deployments.Add(1, new KeyValuePair<string, object?>("result", result));

    public void UploadBytes(long bytes) => _uploadBytes.Record(bytes);

    public void RouteMiss() => _routeMisses.Add(1);
}
