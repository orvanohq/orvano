using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// Defaults shared by <c>orvano</c> and <c>orvano-executor</c>: OpenTelemetry, JSON console logs
/// outside Development, and the health check service that <c>/healthz</c> and <c>/readyz</c> need.
/// Export is off unless <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set (the AppHost sets it for contributors).
/// </summary>
public static class Extensions
{
    private static readonly string[] HealthPaths = ["/healthz", "/readyz"];

    /// <summary>
    /// Every meter Orvano's own code creates, all exported with the metrics. Each is the <c>MeterName</c> of a metrics
    /// class; <c>TelemetryMeterTests</c> fails when a <c>MeterName</c> is missing here or a name here has no class.
    /// </summary>
    /// <summary>
    /// The request option that keeps an outgoing request out of traces. The Auth module sets an option of the same name
    /// (<c>BreachedPasswordCheck.Untraced</c>); keep the two names equal.
    /// </summary>
    public static readonly HttpRequestOptionsKey<bool> UntracedRequest = new("Orvano.Untraced");

    /// <summary>Request paths that record no span: their query carries a single use secret (spec 0066, AC-3).</summary>
    public static IReadOnlyList<string> UntracedPaths { get; } = ["/github/app/callback"];

    public static IReadOnlyList<string> OrvanoMeters { get; } =
        ["Orvano.Api", "Orvano.Pipeline", "Orvano.Secrets", "Orvano.Auth", "Orvano.Projects", "Orvano.Audit", "Orvano.Email", "Orvano.Database", "Orvano.Permissions", "Orvano.Ai", "Orvano.Storage", "Orvano.Realtime", "Orvano.Executor", "Orvano.Functions", "Orvano.Webhooks", "Orvano.Logs", "Orvano.GitHub", "Orvano.Sites", "Orvano.Usage"];

    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.ConfigureJsonConsoleLogging();
        builder.ConfigureOpenTelemetry();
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

    public static TBuilder ConfigureOpenTelemetry<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics =>
            {
                metrics.AddMeter([.. OrvanoMeters])
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation();
            })
            .WithTracing(tracing =>
            {
                tracing.AddSource(builder.Environment.ApplicationName)
                    .AddAspNetCoreInstrumentation(options =>
                        // Keep health probes out of traces, and the GitHub App callback (spec 0066, AC-3), whose query holds
                        // the manifest code and the state.
                        options.Filter = context =>
                            !HealthPaths.Any(path => context.Request.Path.StartsWithSegments(path))
                            && !UntracedPaths.Any(path => context.Request.Path.StartsWithSegments(path)))
                    // Spec 0018: a request marked untraced (the breached password check's range query, whose path
                    // holds 5 characters of a password's hash) records no span.
                    .AddHttpClientInstrumentation(options =>
                        options.FilterHttpRequestMessage = request =>
                            !request.Options.TryGetValue(UntracedRequest, out var untraced) || !untraced);
            });

        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            builder.Services.AddOpenTelemetry().UseOtlpExporter();
        }

        return builder;
    }
}
