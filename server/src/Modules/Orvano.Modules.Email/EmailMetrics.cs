using System.Diagnostics.Metrics;

namespace Orvano.Modules.Email;

/// <summary>The instruments on the <c>Orvano.Email</c> meter (spec 0017, "Observability"). Dry runs are never counted.</summary>
internal sealed class EmailMetrics
{
    public const string MeterName = "Orvano.Email";

    private readonly Counter<long> _sends;
    private readonly Histogram<double> _duration;
    private readonly Counter<long> _recipients;
    private readonly Counter<long> _unsubscribes;
    private readonly Counter<long> _cancellations;

    public EmailMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _sends = meter.CreateCounter<long>("orvano.email.sends", description: "Emails handed to the SMTP server, by kind and result (sent, retry or failed).");
        _recipients = meter.CreateCounter<long>("orvano.email.recipients", description: "Recipients of sends as they are created, by target (users or topic).");
        _unsubscribes = meter.CreateCounter<long>("orvano.email.unsubscribes", description: "Topic opt outs, by who made them (user or link).");
        _cancellations = meter.CreateCounter<long>("orvano.email.send_cancellations", description: "Sends canceled before they went out, by reason (spec 0056).");
        _duration = meter.CreateHistogram<double>("orvano.email.send.duration", unit: "s", description: "Time of one SMTP conversation, connect to quit, by result.");
    }

    /// <summary>Counts the recipients of one send as it is created (spec 0054), and whether it was scheduled (spec 0056).</summary>
    public void Recipients(string target, int count, bool scheduled) =>
        _recipients.Add(count, new KeyValuePair<string, object?>("target", target), new KeyValuePair<string, object?>("scheduled", scheduled ? "true" : "false"));

    /// <summary>Counts one canceled send (spec 0056): <c>caller</c>, <c>creator_lost_access</c>, <c>limit_reached</c>, <c>too_late</c> or <c>dispatch_failed</c>.</summary>
    public void Canceled(string reason) => _cancellations.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>Counts one opt out (spec 0054).</summary>
    public void Unsubscribed(string changedBy) => _unsubscribes.Add(1, new KeyValuePair<string, object?>("changed_by", changedBy));

    /// <summary>
    /// Counts one send attempt and its time. <paramref name="kind"/> is an auth email kind, <c>send</c> (spec 0054),
    /// <c>smtp_test</c> or <c>template_test</c>; <paramref name="result"/> is <c>sent</c>, <c>retry</c>, <c>failed</c> or <c>skipped</c>.
    /// </summary>
    public void Sent(string kind, string result, TimeSpan duration)
    {
        _sends.Add(1, new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("result", result));
        _duration.Record(duration.TotalSeconds, new KeyValuePair<string, object?>("result", result));
    }
}
