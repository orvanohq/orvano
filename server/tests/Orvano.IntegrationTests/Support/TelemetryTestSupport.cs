using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0093: a host on real Kestrel with the metrics port on, and exporters that keep a copy of what an exporter
/// receives, added after service defaults so they see what the scrubbers left (AC-13).
/// </summary>
internal static class TelemetryTestSupport
{
    /// <summary>A host on Kestrel: the main port, the metrics port and what the exporters saw.</summary>
    internal sealed record TelemetryHost(OrvanoAppFactory Host, string Owner, int MainPort, int MetricsPort, SpanSnapshots Spans, LogSnapshots Logs) : IAsyncDisposable
    {
        /// <summary>A plain client of the main port, with no contract check, as an outside caller.</summary>
        public HttpClient Main() => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri($"http://127.0.0.1:{MainPort}") };

        /// <summary>A plain client of the metrics port.</summary>
        public HttpClient Metrics() => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri($"http://127.0.0.1:{MetricsPort}") };

        /// <summary>The scrape text.</summary>
        public async Task<string> ScrapeAsync(CancellationToken cancellationToken)
        {
            using var client = Metrics();
            using var response = await client.GetAsync("/metrics", cancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    /// <summary>
    /// Starts a pipeline test host on Kestrel with the metrics port on. <paramref name="more"/> adds or overrides
    /// settings; the main and metrics ports are free ports picked here.
    /// </summary>
    public static async Task<TelemetryHost> StartTelemetryAsync(PostgresFixture postgres, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? more = null, Action<IServiceCollection>? configure = null)
    {
        var owner = await postgres.CreateDatabaseAsync();
        var main = FreePort();
        var metrics = FreePort();
        var settings = new Dictionary<string, string>
        {
            ["urls"] = $"http://127.0.0.1:{main}",
            ["Telemetry:Prometheus:Enabled"] = "true",
            ["Telemetry:Prometheus:Port"] = metrics.ToString(CultureInfo.InvariantCulture),
            // Export on, as in production, so the host wires its own log pipeline (logs leave only with an endpoint,
            // AC-12); the endpoint is a free port with no listener, so every export fails at once and nothing leaves.
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = $"http://127.0.0.1:{FreePort()}",
            ["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf",
        };
        foreach (var (key, value) in more ?? new Dictionary<string, string>())
        {
            settings[key] = value;
        }

        var spans = new SpanSnapshots();
        var logs = new LogSnapshots();
        var host = PipelineTestHost.Create(owner, settings: AuthTestSupport.Settings(settings), consumers: false, configure: services =>
        {
            services.AddV1Endpoints(MapProbes);
            services.AddOpenTelemetry()
                .WithTracing(tracing => tracing.AddProcessor(new SimpleActivityExportProcessor(spans)))
                .WithLogging(logging => logging.AddProcessor(new SimpleLogRecordExportProcessor(logs)));
            configure?.Invoke(services);
        });
        host.UseKestrel();
        host.KestrelAddress = new Uri($"http://127.0.0.1:{main}");
        await host.StartAsync(cancellationToken);
        return new TelemetryHost(host, owner, main, metrics, spans, logs);
    }

    /// <summary>What <see cref="RunLeakScriptAsync"/> sent and saw.</summary>
    /// <param name="Sent">Every secret and raw request value the script sent; none may reach an exported span, log or metric.</param>
    /// <param name="Project">The project the script worked in.</param>
    /// <param name="RequestId">The <c>Orvano-Request-Id</c> of the script's <c>webhook.list</c> call in the project.</param>
    /// <param name="LogRequestId">The <c>Orvano-Request-Id</c> of the probe call that logged inside the project.</param>
    /// <param name="ReceiverPort">The port of the webhook receiver the test send reached.</param>
    internal sealed record LeakScript(IReadOnlyList<string> Sent, string Project, string RequestId, string LogRequestId, int ReceiverPort);

    private static readonly string[] UserCreated = ["user.created"];

    /// <summary>The category of the probe's log line.</summary>
    public const string ProbeCategory = "Orvano.Tests.Telemetry";

    /// <summary>The text the probe's log line starts with.</summary>
    public const string ProbeLogMessage = "The telemetry probe saw";

    /// <summary>
    /// The shared request script of AC-13: a credential in <c>Authorization</c>, a real and a made up <c>ork_</c> key, a
    /// JSON Web Token, a <c>whsec_</c> secret, an email in a body and in a query, a secret in a query and in a path
    /// segment (an unknown <c>/v1</c> path and a <c>/fn</c> path), a <c>User-Agent</c> and a cookie, the instance claim, a
    /// user made by a key and a sign up, a request that throws, a log line inside a project request, and a webhook test
    /// send to the test receiver at a URL whose path and query hold a secret (one with user info is refused first).
    /// </summary>
    public static async Task<LeakScript> RunLeakScriptAsync(TelemetryHost telemetry, CancellationToken cancellationToken)
    {
        const string Jwt = "eyJhbGciOiJFUzI1NiJ9.eyJzdWIiOiJsZWFrLWp3dC1zdWJqZWN0In0.TEAKJWTSIGNATUREVALUE0123456789";
        const string MadeUpKey = "ork_LEAKMADEUPKEY0123456789ABCDEFGHJKMNPQRSTVWXYZ0123";
        const string Webhook = "whsec_TEAKWHSECVALUE0123456789abcdefABCDEF==";
        const string QueryEmail = "query.person@leak.example.org";
        const string BodyEmail = "body.person@leak.example.org";
        const string UserEmail = "made.user@leak.example.org";
        const string SignUpEmail = "signed.up@leak.example.org";
        const string PathSecret = "LEAKPATHSEGMENT7731";
        const string QuerySecret = "LEAKQUERYVALUE7731";
        const string FnPath = "LEAKFNPATH7731";
        const string FnQuery = "LEAKFNQUERY7731";
        const string Agent = "LeakAgent/7731 (LEAKUSERAGENT7731)";
        const string Cookie = "LEAKCOOKIEVALUE7731";
        const string TraceState = "LEAKTRACESTATE7731";
        const string HookPath = "LEAKHOOKPATH7731";
        const string HookQuery = "LEAKHOOKQUERY7731";
        const string HookUserInfo = "LEAKUSERINFO7731";
        // A marker with no secret pattern, so the probe's line is easy to find; log redaction is pattern based (AC-12).
        const string Probe = "telemetry-probe-marker";

        var host = telemetry.Host;
        var admin = await host.ClaimAsAdminAsync(cancellationToken);
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, cancellationToken, "Leaks");
        await client.CreateUserAsync(key, project, cancellationToken, UserEmail);
        var signUp = await client.SignUpAsync(project, SignUpEmail, cancellationToken);
        var accessToken = signUp.GetProperty("access_token").GetString()!;
        var refreshToken = signUp.GetProperty("refresh_token").GetString()!;

        await using var receiver = new WebhookReceiver();
        var created = await client.CreateWebhookAsync(admin, project, receiver.Url($"/hook/{HookPath}?sig={HookQuery}"), UserCreated);
        var webhookSecret = created.GetProperty("secret").GetString()!;
        var webhookId = created.GetProperty("id").GetString()!;
        using (var refused = await client.SendAsync(InProject(HttpMethod.Post, "/v1/webhooks", admin, project,
            new { url = $"http://hook:{HookUserInfo}@127.0.0.1:{receiver.Port}/hook", events = UserCreated }), cancellationToken))
        {
            Assert.False(refused.IsSuccessStatusCode);
        }

        using (var sent = await client.SendAsync(InProject(HttpMethod.Post, $"/v1/webhooks/{webhookId}/send_test", admin, project, new { }), cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        }

        await host.DeliverWebhooksAsync(telemetry.Owner);
        Assert.NotEmpty(receiver.Requests);

        string requestId;
        using (var list = await client.SendAsync(InProject(HttpMethod.Get, "/v1/webhooks", admin, project), cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            requestId = list.Headers.GetValues(ApiHeaders.RequestId).Single();
        }

        using var main = telemetry.Main();
        main.DefaultRequestHeaders.UserAgent.ParseAdd(Agent);
        main.DefaultRequestHeaders.Add("Cookie", $"{CookieName}={Cookie}");
        // A caller's trace context: the server span adopts it, and its tracestate is a raw header value (AC-10).
        main.DefaultRequestHeaders.Add("traceparent", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        main.DefaultRequestHeaders.Add("tracestate", $"leak={TraceState}");

        await SendAsync(main, HttpMethod.Get, $"/v1/no_such_{PathSecret}/thing?token={QuerySecret}&email={Uri.EscapeDataString(QueryEmail)}", "Bearer", Jwt, cancellationToken);
        await SendAsync(main, HttpMethod.Get, "/v1/storage/buckets", "Bearer", MadeUpKey, cancellationToken);
        await SendAsync(main, HttpMethod.Get, "/v1/storage/buckets", "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{BodyEmail}:{QuerySecret}")), cancellationToken);
        await SendAsync(main, HttpMethod.Get, $"/fn/{project}/{FnPath}/more?q={FnQuery}&email={Uri.EscapeDataString(QueryEmail)}", "Bearer", accessToken, cancellationToken);
        await SendAsync(main, HttpMethod.Post, "/v1/test/throw", null, null, cancellationToken,
            new { email = BodyEmail, secret = Webhook, token = Jwt });

        string logRequestId;
        using (var request = WithKey(HttpMethod.Post, "/v1/test/telemetry/log", key, json: new { text = $"{Probe} {BodyEmail} {MadeUpKey} {Webhook} {Jwt}" }))
        using (var response = await main.SendAsync(request, cancellationToken))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            logRequestId = response.Headers.GetValues(ApiHeaders.RequestId).Single();
        }

        using (var request = WithKey(HttpMethod.Post, "/v1/test/telemetry/throw", key, json: new { text = $"{Probe} {BodyEmail} {Webhook}" }))
        using (var response = await main.SendAsync(request, cancellationToken))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        }

        return new LeakScript(
            [Jwt, MadeUpKey, Webhook, QueryEmail, BodyEmail, UserEmail, SignUpEmail, PathSecret, QuerySecret, FnPath, FnQuery, "LEAKUSERAGENT7731",
             Cookie, TraceState, HookPath, HookQuery, HookUserInfo, key, webhookSecret, accessToken, refreshToken, admin.Cookie, Email, Password,
             SetupToken, "SECRET_TEXT"],
            project, requestId, logRequestId, receiver.Port);
    }

    /// <summary>Every sent value found in <paramref name="text"/>, case insensitively, and any email address.</summary>
    public static IEnumerable<string> Leaks(string text, LeakScript script)
    {
        foreach (var value in script.Sent)
        {
            if (text.Contains(value, StringComparison.OrdinalIgnoreCase))
            {
                yield return value;
            }
        }

        foreach (System.Text.RegularExpressions.Match match in EmailPattern.Matches(text))
        {
            yield return match.Value;
        }
    }

    private static readonly System.Text.RegularExpressions.Regex EmailPattern = new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}");

    private static async Task SendAsync(HttpClient client, HttpMethod method, string path, string? scheme, string? credential, CancellationToken cancellationToken, object? json = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (scheme is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue(scheme, credential);
        }

        if (json is not null)
        {
            request.Content = JsonContent.Create(json);
        }

        using var response = await client.SendAsync(request, cancellationToken);
        _ = await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    private sealed record ProbeText(string Text);

    // Spec 0093, AC-13: a log line and an exception inside a project request, both holding planted secrets.
    private static void MapProbes(RouteGroupBuilder v1)
    {
        var probes = v1.MapGroup("/test/telemetry").ExcludeFromDescription().WithSurface(ApiSurface.Server).RequiresNoScope().RequiresProject();
        probes.MapPost("/log", (ProbeText body, ILoggerFactory loggers) =>
        {
            var logger = loggers.CreateLogger(ProbeCategory);
#pragma warning disable CA1848, CA2254 // A test probe: the message is the point.
            logger.LogWarning(ProbeLogMessage + " {Text}", body.Text);
#pragma warning restore CA1848, CA2254
            return Results.Ok(new { ok = true });
        });
        probes.MapPost("/throw", IResult (ProbeText body) => throw new InvalidOperationException($"The telemetry probe failed with {body.Text}"));
    }

    /// <summary>A port nothing listens on right now.</summary>
    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Every attribute key and value, the name, the status description and the events of an exported span.</summary>
    internal sealed record SpanSnapshot(string Name, ActivityKind Kind, IReadOnlyList<KeyValuePair<string, string>> Tags, string? StatusDescription, int Events, string? TraceState)
    {
        public string? Tag(string key) => Tags.FirstOrDefault(tag => tag.Key == key).Value;

        public override string ToString() => $"{Name} {Kind} [{string.Join(", ", Tags.Select(t => $"{t.Key}={t.Value}"))}] {StatusDescription} events={Events} tracestate={TraceState}";
    }

    /// <summary>Every text of an exported log record.</summary>
    internal sealed record LogSnapshot(string Category, string? Message, string? Body, IReadOnlyList<KeyValuePair<string, string>> Attributes, string? Exception)
    {
        public string? Attribute(string key) => Attributes.FirstOrDefault(a => a.Key == key).Value;

        public override string ToString() => $"{Category}: {Message} | {Body} [{string.Join(", ", Attributes.Select(a => $"{a.Key}={a.Value}"))}] {Exception}";
    }

    /// <summary>An exporter that copies each span it receives.</summary>
    internal sealed class SpanSnapshots : BaseExporter<Activity>
    {
        private readonly ConcurrentQueue<SpanSnapshot> _spans = new();

        public IReadOnlyList<SpanSnapshot> All => [.. _spans];

        public override ExportResult Export(in Batch<Activity> batch)
        {
            foreach (var activity in batch)
            {
                _spans.Enqueue(new SpanSnapshot(activity.DisplayName, activity.Kind,
                    [.. activity.TagObjects.Select(tag => new KeyValuePair<string, string>(tag.Key, Text(tag.Value)))],
                    activity.StatusDescription, activity.Events.Count(), activity.TraceStateString));
            }

            return ExportResult.Success;
        }
    }

    /// <summary>An exporter that copies each log record it receives (records are pooled, so nothing is kept).</summary>
    internal sealed class LogSnapshots : BaseExporter<LogRecord>
    {
        private readonly ConcurrentQueue<LogSnapshot> _logs = new();

        public IReadOnlyList<LogSnapshot> All => [.. _logs];

        public override ExportResult Export(in Batch<LogRecord> batch)
        {
            foreach (var record in batch)
            {
                _logs.Enqueue(new LogSnapshot(record.CategoryName ?? "", record.FormattedMessage, record.Body,
                    [.. (record.Attributes ?? []).Select(a => new KeyValuePair<string, string>(a.Key, Text(a.Value)))],
                    record.Exception?.ToString()));
            }

            return ExportResult.Success;
        }
    }

    private static string Text(object? value) => value switch
    {
        null => "",
        string s => s,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        System.Collections.IEnumerable e => string.Join(",", e.Cast<object?>().Select(Text)),
        _ => value.ToString() ?? "",
    };
}
