using System.Diagnostics.Metrics;
using OpenTelemetry.Metrics;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// The one view function of the meter provider (spec 0093, AC-7 and AC-11): every instrument gets exactly one stream,
/// with the cardinality limit, and the outbound instruments lose the tags that name a host a tenant chose.
/// </summary>
public static class MetricViews
{
    /// <summary>The tags the <c>http.client.*</c> instruments keep: never the server's address or port.</summary>
    public static readonly string[] ClientTags = ["http.request.method", "http.response.status_code", "error.type", "url.scheme", "network.protocol.version"];

    /// <summary>The tags <c>dns.lookup.duration</c> keeps: never the name looked up.</summary>
    public static readonly string[] DnsTags = ["error.type"];

    /// <summary>The stream for <paramref name="instrument"/> under <paramref name="cardinalityLimit"/>.</summary>
    public static MetricStreamConfiguration For(Instrument instrument, int cardinalityLimit)
    {
        ArgumentNullException.ThrowIfNull(instrument);
        if (instrument.Name.StartsWith("http.client.", StringComparison.Ordinal))
        {
            return new MetricStreamConfiguration { TagKeys = ClientTags, CardinalityLimit = cardinalityLimit };
        }

        if (instrument.Name == "dns.lookup.duration")
        {
            return new MetricStreamConfiguration { TagKeys = DnsTags, CardinalityLimit = cardinalityLimit };
        }

        return new MetricStreamConfiguration { CardinalityLimit = cardinalityLimit };
    }
}
