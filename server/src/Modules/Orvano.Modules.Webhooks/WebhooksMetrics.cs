using System.Diagnostics.Metrics;

namespace Orvano.Modules.Webhooks;

/// <summary>The instruments on the <c>Orvano.Webhooks</c> meter (spec 0057, AC-26). Never a URL, a body or a secret.</summary>
internal sealed class WebhooksMetrics
{
    public const string MeterName = "Orvano.Webhooks";

    private readonly Counter<long> _messages;
    private readonly Histogram<double> _duration;
    private readonly Counter<long> _refused;

    public WebhooksMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _messages = meter.CreateCounter<long>("orvano.webhooks.messages", description: "Webhook messages that reached a final state, by outcome (succeeded, the error code, or canceled).");
        _duration = meter.CreateHistogram<double>("orvano.webhooks.request_duration", unit: "s", description: "Time of one webhook request, connect to the answer's headers.");
        _refused = meter.CreateCounter<long>("orvano.webhooks.refused", description: "Webhook requests the outbound guard refused before any byte left, by reason (address_not_allowed or dns_failed).");
    }

    /// <summary>Counts one message that reached a final state.</summary>
    public void Finished(string outcome) => _messages.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    /// <summary>Records one request's time.</summary>
    public void Requested(TimeSpan duration) => _duration.Record(duration.TotalSeconds);

    /// <summary>Counts one refused request.</summary>
    public void Refused(string reason) => _refused.Add(1, new KeyValuePair<string, object?>("reason", reason));
}
