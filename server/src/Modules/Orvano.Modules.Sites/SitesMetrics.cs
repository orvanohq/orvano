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
    private readonly Counter<long> _builds;
    private readonly Histogram<double> _buildDuration;
    private readonly Counter<long> _ssrRequests;
    private readonly Histogram<double> _ssrDuration;
    private readonly Counter<long> _cookiesDropped;
    private readonly Counter<long> _pushDeploys;
    private readonly Counter<long> _prComments;
    private readonly Counter<long> _previewsPruned;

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
        _builds = meter.CreateCounter<long>("orvano.sites.builds", description: "Next.js builds ended, by result (ready, failed) and reason.");
        _buildDuration = meter.CreateHistogram<double>("orvano.sites.build.duration", unit: "ms", description: "From a Next.js build's start to its end.");
        _ssrRequests = meter.CreateCounter<long>("orvano.sites.ssr.requests",
            description: "Requests forwarded to a Next.js deployment, by environment, status class and whether the instance was cold.");
        _ssrDuration = meter.CreateHistogram<double>("orvano.sites.ssr.duration", unit: "ms",
            description: "From a forwarded request to its answer's head, by whether the instance was cold.");
        _cookiesDropped = meter.CreateCounter<long>("orvano.sites.ssr.cookies_dropped",
            description: "Set-Cookie headers of a Next.js answer dropped for naming another domain or an Orvano cookie.");
        _pushDeploys = meter.CreateCounter<long>("orvano.sites.push_deploys",
            description: "GitHub push deploys of sites, by outcome (queued, skipped, superseded, link_changed, duplicate_commit, ready, failed).");
        _prComments = meter.CreateCounter<long>("orvano.sites.pr_comments",
            description: "Pull request comment updates, by outcome (created, updated, forbidden, skipped, failed).");
        _previewsPruned = meter.CreateCounter<long>("orvano.sites.previews_pruned", description: "Preview deployments and aliases the prune deleted, by kind.");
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

    /// <summary>One push deploy outcome for a site (spec 0087, AC-19).</summary>
    public void PushDeploy(string outcome) => _pushDeploys.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>One pull request comment outcome (spec 0087, AC-19).</summary>
    public void PrComment(string outcome) => _prComments.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>Rows the preview prune deleted (spec 0087, AC-19): <c>kind</c> <c>alias</c>, <c>static</c> or <c>nextjs</c>.</summary>
    public void PreviewsPruned(string kind, long count) => _previewsPruned.Add(count, new KeyValuePair<string, object?>("kind", kind));

    public void Deployment(string result) => _deployments.Add(1, new KeyValuePair<string, object?>("result", result));

    public void UploadBytes(long bytes) => _uploadBytes.Record(bytes);

    public void RouteMiss() => _routeMisses.Add(1);

    public void BuildEnded(string result, string? reason, double? durationMs)
    {
        _builds.Add(1, new KeyValuePair<string, object?>("result", result), new KeyValuePair<string, object?>("reason", reason ?? "none"));
        if (durationMs is { } ms)
        {
            _buildDuration.Record(ms);
        }
    }

    public void SsrRequest(string environment, int status, bool coldStart, double headMs)
    {
        _ssrRequests.Add(1, new KeyValuePair<string, object?>("environment", environment), new KeyValuePair<string, object?>("status_class", $"{status / 100}xx"),
            new KeyValuePair<string, object?>("cold_start", coldStart));
        _ssrDuration.Record(headMs, new KeyValuePair<string, object?>("cold_start", coldStart));
    }

    public void CookiesDropped(int count) => _cookiesDropped.Add(count);
}
