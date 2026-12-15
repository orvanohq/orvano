using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// Defaults shared by <c>orvano</c> and <c>orvano-executor</c>: OpenTelemetry, JSON console logs
/// outside Development, and the health check service that <c>/healthz</c> and <c>/readyz</c> need.
/// Export is off unless <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set (the AppHost sets it for contributors, Compose from
/// <c>ORVANO_OTLP_ENDPOINT</c>, spec 0093). Every span and log record passes its scrubber before any exporter.
/// </summary>
public static class Extensions
{
    private static readonly string[] HealthPaths = ["/healthz", "/readyz"];

    /// <summary>
    /// The request option that keeps an outgoing request out of traces. The Auth module sets an option of the same name
    /// (<c>BreachedPasswordCheck.Untraced</c>); keep the two names equal.
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> UntracedRequest = new("Orvano.Untraced");

    /// <summary>Request paths that record no span: their query carries a single use secret (spec 0066, AC-3).</summary>
    public static IReadOnlyList<string> UntracedPaths { get; } = ["/github/app/callback"];

    /// <summary>
    /// Every meter Orvano's own code creates, all exported with the metrics. Each is the <c>MeterName</c> of a metrics
    /// class; <c>TelemetryMeterTests</c> fails when a <c>MeterName</c> is missing here or a name here has no class.
    /// </summary>
    public static IReadOnlyList<string> OrvanoMeters { get; } =
        ["Orvano.Api", "Orvano.Pipeline", "Orvano.Secrets", "Orvano.Auth", "Orvano.Projects", "Orvano.Audit", "Orvano.Email", "Orvano.Database", "Orvano.Permissions", "Orvano.Ai", "Orvano.Storage", "Orvano.Realtime", "Orvano.Executor", "Orvano.Functions", "Orvano.Webhooks", "Orvano.Logs", "Orvano.GitHub", "Orvano.Sites", "Orvano.Usage"];

    /// <summary>
    /// Adds the shared defaults. <paramref name="redactLogText"/> is the text redactor exported log records pass (spec
    /// 0093, AC-12); without one, no OpenTelemetry logger is added and logs stay on stdout only (the executor, AC-9).
    /// </summary>
    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder, Func<string, string>? redactLogText = null) where TBuilder : IHostApplicationBuilder
    {
        builder.ConfigureJsonConsoleLogging();
        builder.ConfigureOpenTelemetry(redactLogText);
        builder.Services.AddHealthChecks();
        return builder;
    }

    /// <summary>
    /// One JSON object per stdout line, with <c>Timestamp</c> (UTC, ISO 8601), <c>LogLevel</c>, <c>Category</c>
    /// and <c>Message</c>. Development keeps the readable console.
    /// </summary>
    public static TBuilder ConfigureJsonConsoleLogging<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        if (builder.Environment.IsDevelopment())
        {
            return builder;
        }

        builder.Logging.AddJsonConsole(options =>
        {
            options.UseUtcTimestamp = true;
            options.IncludeScopes = true;
            // The formatter writes no Timestamp field at all without a format.
            options.TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
            options.JsonWriterOptions = new JsonWriterOptions { Indented = false };
        });

        return builder;
    }

    /// <summary>
    /// The meters, the instrumentation, the scrubbers and, when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set, the OTLP
    /// exporters (spec 0093). The scrubbers are added before any exporter, so an exporter only ever sees scrubbed data.
    /// </summary>
    public static TBuilder ConfigureOpenTelemetry<TBuilder>(this TBuilder builder, Func<string, string>? redactLogText = null) where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        var telemetry = TelemetryOptions.From(builder.Configuration);
        builder.Services.AddSingleton<IValidateOptions<TelemetryOptions>, TelemetryOptionsValidator>();
        builder.Services.AddOptions<TelemetryOptions>().Configure(options => options.Bind(builder.Configuration)).ValidateOnStart();

        var otel = builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics =>
            {
                metrics.AddMeter([.. OrvanoMeters])
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation()
                    // One view for every instrument (spec 0093, AC-11): the series limit, and no tenant host on outbound tags.
                    .AddView(instrument => MetricViews.For(instrument, telemetry.CardinalityLimit));
                if (telemetry.ExportsOtlp)
                {
                    metrics.AddOtlpExporter();
                }
            })
            .WithTracing(tracing =>
            {
                // Spec 0093, AC-10: first, so every exporter added after it sees allowlisted spans only.
                tracing.AddProcessor(new SpanScrubber())
                    .AddSource(builder.Environment.ApplicationName)
                    .AddAspNetCoreInstrumentation(options =>
                    {
                        options.RecordException = false;
                        // Keep health probes out of traces, and the GitHub App callback (spec 0066, AC-3), whose query holds
                        // the manifest code and the state.
                        options.Filter = context =>
                            !HealthPaths.Any(path => context.Request.Path.StartsWithSegments(path))
                            && !UntracedPaths.Any(path => context.Request.Path.StartsWithSegments(path));
                    })
                    // Spec 0018: a request marked untraced (the breached password check's range query, whose path
                    // holds 5 characters of a password's hash) records no span. Spec 0093 marks the requests to an
                    // address a tenant or caller chose the same way.
                    .AddHttpClientInstrumentation(options =>
                    {
                        options.RecordException = false;
                        options.FilterHttpRequestMessage = request =>
                            !request.Options.TryGetValue(UntracedRequest, out var untraced) || !untraced;
                    });
                if (telemetry.ExportsOtlp)
                {
                    tracing.AddOtlpExporter();
                }
            });

        // Spec 0093, AC-12: logs leave only through the redactor, and only when something exports them, so an
        // install with export off pays nothing per log line.
        if (redactLogText is not null && telemetry.ExportsOtlp)
        {
            otel.WithLogging(
                logging =>
                {
                    // Spec 0093, AC-12: first, so every exporter added after it sees redacted records only.
                    logging.AddProcessor(new LogScrubber(redactLogText));
                    logging.AddOtlpExporter();
                },
                options =>
                {
                    options.IncludeFormattedMessage = true;
                    // Scopes cannot be filtered on a record; the scrubber adds the request's IDs from the span instead.
                    options.IncludeScopes = false;
                });
        }

        return builder;
    }
}
