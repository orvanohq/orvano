using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using Orvano.Infrastructure.Redaction;

namespace Orvano.UnitTests;

/// <summary>Spec 0093: the span and log scrubbers, the metric views and the log text redactor.</summary>
public sealed class TelemetryUnitTests
{
    private const string SourceName = "Orvano.Tests.TelemetryUnit";
    private const string Key = "ork_ABCDEFGHJKMNPQRSTVWXYZ0123456789ABCDEFGHJKMNPQRS";

    [Fact]
    public void A_server_span_keeps_only_the_allowlist() // covers: AC-10
    {
        using var listening = Listen();
        using var source = new ActivitySource(SourceName);
        using var activity = source.StartActivity("GET /v1/things/{id}", ActivityKind.Server)!;
        activity.SetTag("http.request.method", "GET");
        activity.SetTag("http.route", "/v1/things/{id}");
        activity.SetTag("http.response.status_code", 404);
        activity.SetTag("orvano.request_id", "req_1");
        activity.SetTag("url.path", "/v1/things/secret-path");
        activity.SetTag("url.query", "?token=secret");
        activity.SetTag("user_agent.original", "agent");
        activity.SetTag("client.address", "203.0.113.9");
        activity.SetTag("server.address", "attacker.example.org");
        activity.SetTag("http.request.header.authorization", "Bearer x");
        activity.SetStatus(ActivityStatusCode.Error, "detail with " + Key);
        activity.TraceStateString = "leak=" + Key;

        SpanScrubber.Scrub(activity);

        Assert.Equal(["http.request.method", "http.response.status_code", "http.route", "orvano.request_id"],
            activity.TagObjects.Select(tag => tag.Key).Order(StringComparer.Ordinal));
        Assert.Null(activity.StatusDescription);
        Assert.Equal("", activity.TraceStateString);
        Assert.Equal(ActivityStatusCode.Error, activity.Status);
        Assert.True(activity.Recorded);
    }

    [Fact]
    public void A_child_span_carries_no_trace_state_of_a_parent_still_open() // covers: AC-10
    {
        using var listening = Listen();
        using var source = new ActivitySource(SourceName);
        using var parent = source.StartActivity("GET /v1/things/{id}", ActivityKind.Server)!;
        parent.TraceStateString = "leak=" + Key;
        using var child = source.StartActivity("POST", ActivityKind.Client)!;

        SpanScrubber.Scrub(child);

        Assert.Same(parent, child.Parent);
        Assert.Equal("", child.TraceStateString);
    }

    [Theory]
    [InlineData("https://user:pass@hooks.example.org:8443/path/secret?sig=abc#frag", "https://hooks.example.org:8443")]
    [InlineData("http://10.0.0.5/x?y=1", "http://10.0.0.5:80")]
    [InlineData("not a url", null)]
    public void A_client_span_keeps_its_server_and_only_the_origin_of_its_url(string url, string? origin) // covers: AC-10
    {
        using var listening = Listen();
        using var source = new ActivitySource(SourceName);
        using var activity = source.StartActivity("POST", ActivityKind.Client)!;
        activity.SetTag("url.full", url);
        activity.SetTag("server.address", "hooks.example.org");
        activity.SetTag("server.port", 8443);
        activity.SetTag("url.path", "/path/secret");

        SpanScrubber.Scrub(activity);

        Assert.Equal(origin, activity.GetTagItem("url.full") as string);
        Assert.Equal("hooks.example.org", activity.GetTagItem("server.address"));
        Assert.Null(activity.GetTagItem("url.path"));
    }

    [Fact]
    public void A_span_with_an_event_is_not_recorded() // covers: AC-10
    {
        using var listening = Listen();
        using var source = new ActivitySource(SourceName);
        using var activity = source.StartActivity("GET", ActivityKind.Server)!;
        activity.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection { ["exception.message"] = Key }));

        SpanScrubber.Scrub(activity);

        Assert.False(activity.Recorded);
    }

    [Fact]
    public void A_server_span_drops_the_host_it_was_sent_and_a_client_span_keeps_it() // covers: AC-10
    {
        Assert.DoesNotContain("server.address", (IReadOnlySet<string>)SpanScrubber.Kept);
        Assert.DoesNotContain("url.full", (IReadOnlySet<string>)SpanScrubber.Kept);
        Assert.Contains("server.address", (IReadOnlySet<string>)SpanScrubber.ClientKept);
    }

    [Theory]
    [InlineData("http.client.request.duration", new[] { "error.type", "http.request.method", "http.response.status_code", "network.protocol.version", "url.scheme" })]
    [InlineData("http.client.active_requests", new[] { "error.type", "http.request.method", "http.response.status_code", "network.protocol.version", "url.scheme" })]
    [InlineData("dns.lookup.duration", new[] { "error.type" })]
    [InlineData("http.server.request.duration", null)]
    [InlineData("orvano.jobs.ready", null)]
    public void Every_instrument_gets_one_view_with_the_limit(string name, string[]? tagKeys) // covers: AC-7, AC-11
    {
        using var meter = new Meter(SourceName);
        var instrument = meter.CreateHistogram<double>(name);

        var view = MetricViews.For(instrument, 321);

        Assert.NotNull(view);
        Assert.Equal(321, view.CardinalityLimit);
        if (tagKeys is null)
        {
            Assert.Null(view.TagKeys);
        }
        else
        {
            Assert.Equal(tagKeys, view.TagKeys!.Order(StringComparer.Ordinal));
        }
    }

    [Theory]
    [InlineData("Signed up ada@example.org with " + Key, "Signed up [email] with [redacted]")]
    [InlineData("to First.Last+tag@mail.example.co.uk.", "to [email].")]
    [InlineData("plain text 42", "plain text 42")]
    public void Log_text_loses_credentials_and_emails(string text, string expected) // covers: AC-12
    {
        Assert.Equal(expected, TelemetryText.Redact(text));
    }

    [Fact]
    public async Task An_exporter_added_after_service_defaults_sees_only_scrubbed_spans_and_logs() // covers: AC-10, AC-12, AC-13
    {
        var spans = new SpanRecorder();
        var logs = new LogRecorder();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        // Export on (logs leave only with an endpoint); nothing listens on the discard port, so nothing leaves.
        builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:9";
        builder.Configuration["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
        builder.AddServiceDefaults(TelemetryText.Redact);
        builder.Services.AddOpenTelemetry()
            .WithTracing(tracing => tracing.AddSource(SourceName).AddProcessor(new SimpleActivityExportProcessor(spans)))
            .WithLogging(logging => logging.AddProcessor(new SimpleLogRecordExportProcessor(logs)));
        using var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Orvano.Tests.Order");

        using (var source = new ActivitySource(SourceName))
        using (var activity = source.StartActivity("GET", ActivityKind.Server))
        {
            Assert.NotNull(activity);
            activity.SetTag("orvano.request_id", "req_order");
            activity.SetTag("orvano.project_id", "prj_order");
            activity.SetTag("url.path", "/secret-path");
#pragma warning disable CA1848 // A test of what a log line becomes.
            logger.LogWarning(new InvalidOperationException("message with " + Key), "Saw {Email} and {Key}", "ada@example.org", Key);
#pragma warning restore CA1848
        }

        await host.StopAsync(TestContext.Current.CancellationToken);

        var span = Assert.Single(spans.All);
        Assert.DoesNotContain(span, tag => tag.Key == "url.path");
        Assert.Contains(span, tag => tag.Key == "orvano.request_id" && tag.Value == "req_order");

        var record = Assert.Single(logs.All, r => r.Category == "Orvano.Tests.Order");
        Assert.Equal("Saw [email] and [redacted]", record.Message);
        Assert.Null(record.Exception);
        Assert.Equal("req_order", record.Attributes["request_id"]);
        Assert.Equal("prj_order", record.Attributes["project_id"]);
        Assert.Equal(typeof(InvalidOperationException).FullName, record.Attributes["exception.type"]);
        Assert.DoesNotContain(record.Attributes.Values, value => value.Contains("ada@", StringComparison.Ordinal) || value.Contains(Key, StringComparison.Ordinal) || value.Contains("message with", StringComparison.Ordinal));
    }

    [Fact]
    public void Logs_are_exported_only_with_a_redactor_and_an_endpoint() // covers: AC-9, AC-12
    {
        Assert.DoesNotContain(Defaults(redact: false, endpoint: true).Services, IsOpenTelemetryLogger);
        Assert.DoesNotContain(Defaults(redact: true, endpoint: false).Services, IsOpenTelemetryLogger);
        Assert.Contains(Defaults(redact: true, endpoint: true).Services, IsOpenTelemetryLogger);
    }

    private static HostApplicationBuilder Defaults(bool redact, bool endpoint)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        if (endpoint)
        {
            builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://127.0.0.1:9";
        }

        return redact ? builder.AddServiceDefaults(TelemetryText.Redact) : builder.AddServiceDefaults();
    }

    private static bool IsOpenTelemetryLogger(ServiceDescriptor descriptor)
    {
        if (descriptor.ServiceType != typeof(ILoggerProvider))
        {
            return false;
        }

        var name = descriptor.ImplementationType?.Name ?? descriptor.ImplementationFactory?.Method.ReturnType.Name ?? "";
        var factoryNamespace = descriptor.ImplementationFactory?.Method.DeclaringType?.Namespace ?? "";
        return name.Contains("OpenTelemetry", StringComparison.Ordinal) || factoryNamespace.StartsWith("OpenTelemetry", StringComparison.Ordinal);
    }

    private static ActivityListener Listen()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private sealed class SpanRecorder : BaseExporter<Activity>
    {
        private readonly ConcurrentQueue<List<KeyValuePair<string, string>>> _spans = new();

        public IReadOnlyList<List<KeyValuePair<string, string>>> All => [.. _spans];

        public override ExportResult Export(in Batch<Activity> batch)
        {
            foreach (var activity in batch)
            {
                _spans.Enqueue([.. activity.TagObjects.Select(tag => new KeyValuePair<string, string>(tag.Key, Convert.ToString(tag.Value, CultureInfo.InvariantCulture) ?? ""))]);
            }

            return ExportResult.Success;
        }
    }

    private sealed record LogCopy(string Category, string? Message, string? Exception, Dictionary<string, string> Attributes);

    private sealed class LogRecorder : BaseExporter<LogRecord>
    {
        private readonly ConcurrentQueue<LogCopy> _logs = new();

        public IReadOnlyList<LogCopy> All => [.. _logs];

        public override ExportResult Export(in Batch<LogRecord> batch)
        {
            foreach (var record in batch)
            {
                var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (key, value) in record.Attributes ?? [])
                {
                    attributes[key] = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                }

                _logs.Enqueue(new LogCopy(record.CategoryName ?? "", record.FormattedMessage, record.Exception?.ToString(), attributes));
            }

            return ExportResult.Success;
        }
    }
}
