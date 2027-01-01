using Microsoft.Extensions.Hosting;
using static Orvano.IntegrationTests.TelemetryTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0093, AC-10 and AC-13: no secret or raw request value reaches an exported span.</summary>
public sealed class TelemetrySpanLeakTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Exported_spans_hold_only_allowlisted_attributes_and_none_of_the_sent_values() // covers: AC-5, AC-6, AC-10, AC-13
    {
        await using var telemetry = await StartTelemetryAsync(postgres, Cancel);
        var script = await RunLeakScriptAsync(telemetry, Cancel);
        var spans = telemetry.Spans.All;
        Assert.NotEmpty(spans);

        foreach (var span in spans)
        {
            var text = span.ToString();
            Assert.True(!Leaks(text, script).Any(), $"A span holds a sent value ({string.Join(", ", Leaks(text, script))}): {text}");
            Assert.Equal(0, span.Events);
            Assert.Null(span.StatusDescription);
            Assert.True(string.IsNullOrEmpty(span.TraceState));
            foreach (var (key, _) in span.Tags)
            {
                var allowed = SpanScrubber.Kept.Contains(key)
                    || (span.Kind == System.Diagnostics.ActivityKind.Client && (SpanScrubber.ClientKept.Contains(key) || key == "url.full"));
                Assert.True(allowed, $"The span keeps {key}: {text}");
            }

            if (span.Tag("url.full") is { } url)
            {
                var parsed = new Uri(url);
                Assert.Equal("/", parsed.AbsolutePath);
                Assert.Empty(parsed.Query);
                Assert.Empty(parsed.UserInfo);
            }
        }

        // The webhook send and its refused twin record no client span to the receiver: they are untraced (AC-10).
        var receiver = script.ReceiverPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.DoesNotContain(spans, span => span.Kind == System.Diagnostics.ActivityKind.Client && span.Tag("server.port") == receiver);

        // The request's server span carries its ID, its project and the operation it matched (AC-5, AC-6).
        var request = Assert.Single(spans, span => span.Kind == System.Diagnostics.ActivityKind.Server && span.Tag("orvano.request_id") == script.RequestId);
        Assert.Equal(script.Project, request.Tag("orvano.project_id"));
        Assert.Equal("webhook.list", request.Tag("orvano.operation"));
        Assert.Equal("/v1/webhooks/", request.Tag("http.route"));

        // A request on the metrics port records no span (AC-2).
        // Every request on a main port gets a request ID in stage 2, so a server span without one came from the metrics port,
        // which answers before routing. The listener hears every host in the process (another test's OIDC stub has routes
        // and no request ID), so only a span with neither counts.
        await telemetry.ScrapeAsync(Cancel);
        Assert.DoesNotContain(telemetry.Spans.All, span => span.Kind == System.Diagnostics.ActivityKind.Server && span.Tag("orvano.request_id") is null
            && span.Tag("http.route") is null);
    }
}
