using System.Diagnostics;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;

namespace Orvano.Host.Telemetry;

/// <summary>
/// The Prometheus metrics port (spec 0093, AC-1 to AC-3). Off by default. When on, the host listens on a second port
/// that no Caddy block forwards to, and a request is on it only when the socket's local port says so: no header, host
/// or forwarded value can make the main port serve metrics or the metrics port serve anything else.
/// </summary>
internal static class MetricsPort
{
    /// <summary>The scrape path.</summary>
    public const string Path = "/metrics";

    /// <summary>
    /// Registers the settings and, when enabled, appends the metrics address to the host's addresses and adds the
    /// Prometheus reader to the one meter provider service defaults built.
    /// </summary>
    public static WebApplicationBuilder AddOrvanoMetricsPort(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var section = builder.Configuration.GetSection(PrometheusOptions.Section);
        var main = TelemetryPorts.MainAddresses(builder.Configuration);
        var kestrelEndpoints = builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Any();
        builder.Services.AddSingleton<IValidateOptions<PrometheusOptions>>(new PrometheusOptionsValidator(TelemetryPorts.Ports(main), kestrelEndpoints));
        builder.Services.AddOptions<PrometheusOptions>().Bind(section).ValidateOnStart();

        var options = section.Get<PrometheusOptions>() ?? new PrometheusOptions();
        if (!options.Enabled)
        {
            return builder;
        }

        builder.WebHost.UseUrls([.. main, TelemetryPorts.MetricsAddress(options.Port, TelemetryPorts.InContainer())]);
        builder.Services.AddOpenTelemetry().WithMetrics(metrics =>
            metrics.AddPrometheusExporter(exporter => exporter.ScrapeResponseCacheDurationMilliseconds = 0));
        return builder;
    }

    /// <summary>
    /// The first middleware: answers every request on the metrics port, the scrape with the metrics and anything else
    /// with an empty <c>404</c>, before WebSockets and the API pipeline. Does nothing when the port is off.
    /// </summary>
    public static WebApplication UseOrvanoMetricsPort(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var options = app.Services.GetRequiredService<IOptions<PrometheusOptions>>().Value;
        if (!options.Enabled)
        {
            return app;
        }

        var port = options.Port;
        app.MapWhen(context => IsOn(context, port), branch =>
        {
            branch.Use((context, next) =>
            {
                Quiet(context);
                return next(context);
            });
            branch.UseOpenTelemetryPrometheusScrapingEndpoint(context => IsScrape(context, port));
            branch.Run(context =>
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            });
        });
        return app;
    }

    /// <summary>Whether the request came in on the metrics port. A local port of 0 (an in memory server) never does.</summary>
    public static bool IsOn(HttpContext context, int port)
    {
        ArgumentNullException.ThrowIfNull(context);
        return port > 0 && context.Connection.LocalPort == port;
    }

    /// <summary>Whether the request is the scrape: on the metrics port, <c>GET /metrics</c> exactly.</summary>
    public static bool IsScrape(HttpContext context, int port) =>
        IsOn(context, port) && HttpMethods.IsGet(context.Request.Method) && context.Request.Path.Equals(Path, StringComparison.Ordinal);

    // A request on the metrics port records no span and is not counted in the request metrics (AC-2).
    private static void Quiet(HttpContext context)
    {
        if (context.Features.Get<IHttpActivityFeature>()?.Activity is { } activity)
        {
            activity.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
            activity.IsAllDataRequested = false;
        }

        if (context.Features.Get<IHttpMetricsTagsFeature>() is { } metrics)
        {
            metrics.MetricsDisabled = true;
        }
    }
}
