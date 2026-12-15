using System.Text.RegularExpressions;
using static Orvano.IntegrationTests.TelemetryTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0093, AC-7, AC-11 and AC-13: no secret or raw request value reaches a metric label.</summary>
public sealed partial class TelemetryMetricLeakTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_scrape_holds_none_of_the_sent_values_and_counts_requests_per_project() // covers: AC-2, AC-5, AC-7, AC-11, AC-13
    {
        await using var telemetry = await StartTelemetryAsync(postgres, Cancel);
        var script = await RunLeakScriptAsync(telemetry, Cancel);

        var text = await telemetry.ScrapeAsync(Cancel);

        Assert.True(!Leaks(text, script).Any(), $"The scrape holds a sent value: {string.Join(", ", Leaks(text, script))}");
        Assert.Matches($"http_server_request_duration_seconds_count\\{{[^}}]*orvano_project_id=\"{script.Project}\"", text);
        Assert.Contains("orvano_jobs_ready", text, StringComparison.Ordinal);
        Assert.DoesNotContain("request_id", text, StringComparison.Ordinal);

        // Outbound request metrics name no host or port (AC-11).
        foreach (Match line in ClientSeries().Matches(text))
        {
            Assert.DoesNotContain("server_address", line.Value, StringComparison.Ordinal);
            Assert.DoesNotContain("server_port", line.Value, StringComparison.Ordinal);
        }

        // A scrape is not counted as a request (AC-2).
        Assert.DoesNotContain("http_route=\"/metrics\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_the_project_label_off_no_series_names_a_project() // covers: AC-7
    {
        await using var telemetry = await StartTelemetryAsync(postgres, Cancel, new Dictionary<string, string> { ["Telemetry:Metrics:ProjectLabel"] = "false" });
        var script = await RunLeakScriptAsync(telemetry, Cancel);

        var text = await telemetry.ScrapeAsync(Cancel);

        // Test hosts share one process, and a meter provider hears every host's meters, so only this host's project counts.
        Assert.DoesNotContain(script.Project, text, StringComparison.Ordinal);
        Assert.Contains("http_server_request_duration_seconds_count", text, StringComparison.Ordinal);
        Assert.Contains(telemetry.Spans.All, span => span.Tag("orvano.project_id") == script.Project);
    }

    [GeneratedRegex("^http_client_[^\\n]*$", RegexOptions.Multiline)]
    private static partial Regex ClientSeries();
}
