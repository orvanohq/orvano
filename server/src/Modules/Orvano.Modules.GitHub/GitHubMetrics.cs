using System.Diagnostics.Metrics;

namespace Orvano.Modules.GitHub;

/// <summary>The instruments on the <c>Orvano.GitHub</c> meter (spec 0066, AC-18). Never a token, key, code or body.</summary>
internal sealed class GitHubMetrics
{
    public const string MeterName = "Orvano.GitHub";

    private readonly Counter<long> _webhooks;
    private readonly Counter<long> _requests;
    private readonly Histogram<double> _duration;

    public GitHubMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _webhooks = meter.CreateCounter<long>("orvano.github.webhooks",
            description: "GitHub deliveries received, by event (push, ping, other) and outcome (accepted, ignored, stale, duplicate, signature_invalid, invalid, too_large, not_configured, rate_limited, failed).");
        _requests = meter.CreateCounter<long>("orvano.github.requests", description: "Calls to GitHub, by operation and outcome (ok, not_found, forbidden, rate_limited, unavailable).");
        _duration = meter.CreateHistogram<double>("orvano.github.request.duration", unit: "ms", description: "Time of one call to GitHub, by operation.");
    }

    public void Webhook(string @event, string outcome) =>
        _webhooks.Add(1, new KeyValuePair<string, object?>("event", @event is "push" or "ping" ? @event : "other"), new KeyValuePair<string, object?>("outcome", outcome));

    public void Request(string operation, string outcome, TimeSpan duration)
    {
        _requests.Add(1, new KeyValuePair<string, object?>("operation", operation), new KeyValuePair<string, object?>("outcome", outcome));
        _duration.Record(duration.TotalMilliseconds, new KeyValuePair<string, object?>("operation", operation));
    }
}
