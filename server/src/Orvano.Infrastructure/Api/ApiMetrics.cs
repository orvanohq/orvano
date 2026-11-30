using System.Diagnostics.Metrics;

namespace Orvano.Infrastructure.Api;

/// <summary>The counters on the <c>Orvano.Api</c> meter (spec 0006, "Observability").</summary>
public sealed class ApiMetrics
{
    /// <summary>The meter name that service defaults export.</summary>
    public const string MeterName = "Orvano.Api";

    private readonly Counter<long> _problems;
    private readonly Counter<long> _rateLimitRejections;
    private readonly Counter<long> _idempotency;
    private readonly Counter<long> _dryRuns;

    public ApiMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _problems = meter.CreateCounter<long>("orvano.api.problems", description: "Problem responses, by code.");
        _rateLimitRejections = meter.CreateCounter<long>("orvano.api.rate_limit.rejections", description: "Requests refused by the rate limit, by tier.");
        _idempotency = meter.CreateCounter<long>("orvano.api.idempotency", description: "Idempotency key outcomes.");
        _dryRuns = meter.CreateCounter<long>("orvano.api.dry_runs", description: "Dry run requests.");
    }

    internal void Problem(string code) => _problems.Add(1, new KeyValuePair<string, object?>("code", code));

    internal void RateLimitRejected(string tier) => _rateLimitRejections.Add(1, new KeyValuePair<string, object?>("tier", tier));

    internal void Idempotency(string outcome) => _idempotency.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    internal void DryRun() => _dryRuns.Add(1);
}
