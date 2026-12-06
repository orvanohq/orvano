using System.Diagnostics.Metrics;

namespace Orvano.Modules.Email;

/// <summary>The instruments on the <c>Orvano.Email</c> meter (spec 0017, "Observability"). Dry runs are never counted.</summary>
internal sealed class EmailMetrics
{
    public const string MeterName = "Orvano.Email";

    private readonly Counter<long> _sends;
    private readonly Histogram<double> _duration;

    public EmailMetrics(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        var meter = meterFactory.Create(MeterName);
        _sends = meter.CreateCounter<long>("orvano.email.sends", description: "Emails handed to the SMTP server, by kind and result (sent, retry or failed).");
        _duration = meter.CreateHistogram<double>("orvano.email.send.duration", unit: "s", description: "Time of one SMTP conversation, connect to quit, by result.");
    }

    /// <summary>Counts one send attempt and its time. <paramref name="kind"/> is an auth email kind, <c>smtp_test</c> or <c>template_test</c>.</summary>
    public void Sent(string kind, string result, TimeSpan duration)
    {
        _sends.Add(1, new KeyValuePair<string, object?>("kind", kind), new KeyValuePair<string, object?>("result", result));
        _duration.Record(duration.TotalSeconds, new KeyValuePair<string, object?>("result", result));
    }
}
