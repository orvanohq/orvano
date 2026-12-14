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
    private readonly Counter<long> _domainChecks;
    private readonly Counter<long> _tlsAsks;

    public SitesMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _requests = meter.CreateCounter<long>("orvano.sites.requests", description: "Site requests answered, by environment (production, preview, none), status class (2xx, 3xx, 4xx, 5xx) and address (site, domain).");
        _deployments = meter.CreateCounter<long>("orvano.sites.deployments", description: "Deployment uploads, by result (created, refused, too_large, failed).");
        _uploadBytes = meter.CreateHistogram<long>("orvano.sites.upload.bytes", unit: "By", description: "New bytes stored by one deployment upload.");
        _routeMisses = meter.CreateCounter<long>("orvano.sites.route_cache.misses", description: "Route lookups that went to the database.");
        _domainChecks = meter.CreateCounter<long>("orvano.sites.domain_checks", description: "Custom domain ownership checks, by trigger (verify, job) and result.");
        _tlsAsks = meter.CreateCounter<long>("orvano.sites.tls_asks", description: "TLS ask answers, by kind (site, domain) and answer (ok, no).");
    }

    public void Request(string environment, int status, string address) =>
        _requests.Add(1, new KeyValuePair<string, object?>("environment", environment), new KeyValuePair<string, object?>("status_class", $"{status / 100}xx"),
            new KeyValuePair<string, object?>("address", address));

    /// <summary>One ownership check (spec 0083): <c>trigger</c> <c>verify</c> or <c>job</c>, and its result.</summary>
    public void DomainCheck(string trigger, string result) =>
        _domainChecks.Add(1, new KeyValuePair<string, object?>("trigger", trigger), new KeyValuePair<string, object?>("result", result));

    /// <summary>One TLS ask (spec 0083): <c>kind</c> <c>site</c> or <c>domain</c>, and the answer.</summary>
    public void TlsAsk(string kind, bool approved) =>
        _tlsAsks.Add(1, new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("answer", approved ? "ok" : "no"));

    public void Deployment(string result) => _deployments.Add(1, new KeyValuePair<string, object?>("result", result));

    public void UploadBytes(long bytes) => _uploadBytes.Record(bytes);

    public void RouteMiss() => _routeMisses.Add(1);
}
