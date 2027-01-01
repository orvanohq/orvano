using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.TelemetryTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The Prometheus metrics port (spec 0093, AC-1 to AC-4) on real Kestrel.</summary>
public sealed partial class TelemetryPortTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_metrics_port_answers_the_scrape_and_nothing_else() // covers: AC-1, AC-2
    {
        await using var telemetry = await StartTelemetryAsync(postgres, Cancel);
        using (var main = telemetry.Main())
        using (var health = await main.GetAsync("/healthz", Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }

        var text = await telemetry.ScrapeAsync(Cancel);
        Assert.Contains("http_server_request_duration_seconds", text, StringComparison.Ordinal);

        using var metrics = telemetry.Metrics();
        foreach (var (method, path) in new[] { ("HEAD", "/metrics"), ("POST", "/metrics"), ("GET", "/metrics/"), ("GET", "/METRICS"), ("GET", "/healthz"), ("GET", "/v1/projects"), ("GET", "/metrics-x") })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            using var response = await metrics.SendAsync(request, Cancel);
            Assert.True(response.StatusCode == HttpStatusCode.NotFound, $"{method} {path} answered {(int)response.StatusCode}");
            Assert.Empty(await response.Content.ReadAsByteArrayAsync(Cancel));
        }
    }

    [Theory]
    [InlineData(null, null)] // the instance host
    [InlineData("blog.sites.test.localhost", null)] // a site host
    [InlineData("shop.example.test", "1")] // a custom domain host, as Caddy's catch all block marks it
    public async Task The_main_port_answers_metrics_as_it_answers_any_unknown_path(string? hostName, string? customDomain) // covers: AC-3
    {
        await using var telemetry = await StartTelemetryAsync(postgres, Cancel);
        using var main = telemetry.Main();

        var metrics = await AnswerAsync(main, "/metrics", hostName, customDomain);
        var other = await AnswerAsync(main, "/metrics-x", hostName, customDomain);

        Assert.Equal(other.Status, metrics.Status);
        Assert.Equal(other.ContentType, metrics.ContentType);
        Assert.Equal(other.Body.Replace("metrics-x", "metrics", StringComparison.Ordinal), metrics.Body);
        Assert.DoesNotContain("# TYPE", metrics.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_host_or_forwarded_header_makes_the_main_port_serve_metrics() // covers: AC-2, AC-3
    {
        await using var telemetry = await StartTelemetryAsync(postgres, Cancel);
        using var main = telemetry.Main();
        var port = telemetry.MetricsPort.ToString(CultureInfo.InvariantCulture);
        (string Name, string Value)[][] spoofs =
        [
            [("Host", $"127.0.0.1:{port}")],
            [("Host", $"localhost:{port}"), ("X-Forwarded-Host", $"localhost:{port}")],
            [("X-Forwarded-Port", port), ("X-Forwarded-Proto", "http"), ("X-Forwarded-For", "127.0.0.1")],
            [("Forwarded", $"for=127.0.0.1;host=localhost:{port};proto=http")],
        ];

        foreach (var headers in spoofs)
        {
            var metrics = await SpoofedAsync(main, "/metrics", headers);
            var other = await SpoofedAsync(main, "/metrics-x", headers);

            Assert.Equal(other.Status, metrics.Status);
            Assert.Equal(other.Body.Replace("metrics-x", "metrics", StringComparison.Ordinal), metrics.Body);
            Assert.DoesNotContain("# TYPE", metrics.Body, StringComparison.Ordinal);
        }
    }

    private static async Task<(HttpStatusCode Status, string Body)> SpoofedAsync(HttpClient client, string path, (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        foreach (var (name, value) in headers)
        {
            if (name == "Host")
            {
                request.Headers.Host = value;
            }
            else
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }

        using var response = await client.SendAsync(request, Cancel);
        var body = await response.Content.ReadAsStringAsync(Cancel);
        return (response.StatusCode, RequestIds().Replace(body, "<id>"));
    }

    [Fact]
    public async Task With_the_port_off_nothing_listens_on_it() // covers: AC-1
    {
        var port = FreePort();
        await using var telemetry = await StartTelemetryAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Telemetry:Prometheus:Enabled"] = "false",
            ["Telemetry:Prometheus:Port"] = port.ToString(CultureInfo.InvariantCulture),
        });
        using (var main = telemetry.Main())
        using (var response = await main.GetAsync("/healthz", Cancel))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("/metrics", Cancel));
    }

    [Theory]
    [InlineData("Telemetry:Prometheus:Port", "80", "Telemetry:Prometheus:Port")]
    [InlineData("Telemetry:Prometheus:Port", "65536", "Telemetry:Prometheus:Port")]
    [InlineData("Telemetry:Prometheus:Port", "5099", "Telemetry:Prometheus:Port")] // the main port
    [InlineData("Kestrel:Endpoints:Main:Url", "http://127.0.0.1:5098", "Kestrel:Endpoints")] // replaces every urls address
    [InlineData("OTEL_EXPORTER_OTLP_ENDPOINT", "ftp://collector:4317", "OTEL_EXPORTER_OTLP_ENDPOINT")]
    [InlineData("OTEL_EXPORTER_OTLP_ENDPOINT", "collector:4317", "OTEL_EXPORTER_OTLP_ENDPOINT")]
    [InlineData("OTEL_EXPORTER_OTLP_PROTOCOL", "udp", "OTEL_EXPORTER_OTLP_PROTOCOL")]
    [InlineData("Telemetry:Metrics:CardinalityLimit", "5", "Telemetry:Metrics:CardinalityLimit")]
    public async Task A_bad_telemetry_setting_stops_startup_and_names_the_setting(string key, string value, string named) // covers: AC-4, AC-7, AC-8
    {
        await using var factory = Create(UnreachableDatabase, new Dictionary<string, string>
        {
            ["urls"] = "http://127.0.0.1:5099",
            ["Telemetry:Prometheus:Enabled"] = "true",
            [key] = value,
        }, withProbes: false);

        var failure = factory.StartupValidationFailure();

        Assert.NotNull(failure);
        Assert.Contains(failure.Failures, message => message.Contains(named, StringComparison.Ordinal));
    }

    private static async Task<(HttpStatusCode Status, string? ContentType, string Body)> AnswerAsync(HttpClient client, string path, string? hostName, string? customDomain)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (hostName is not null)
        {
            request.Headers.Host = hostName;
        }

        if (customDomain is not null)
        {
            request.Headers.Add("Orvano-Custom-Domain", customDomain);
        }

        using var response = await client.SendAsync(request, Cancel);
        var body = await response.Content.ReadAsStringAsync(Cancel);

        // Each answer carries its own request and trace IDs.
        body = RequestIds().Replace(body, "<id>");
        return (response.StatusCode, response.Content.Headers.ContentType?.MediaType, body);
    }

    [GeneratedRegex("(req|trc)_[0-9A-Za-z]+|[0-9a-f]{32}|[0-9a-f]{16}")]
    private static partial Regex RequestIds();
}
