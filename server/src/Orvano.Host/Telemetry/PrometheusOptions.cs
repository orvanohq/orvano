using Microsoft.Extensions.Options;

namespace Orvano.Host.Telemetry;

/// <summary>The <c>Telemetry:Prometheus</c> settings (spec 0093, AC-1 and AC-4), validated at startup.</summary>
internal sealed class PrometheusOptions
{
    public const string Section = "Telemetry:Prometheus";

    /// <summary>Whether the metrics port listens. Default off (Compose <c>ORVANO_METRICS_ENABLED</c>).</summary>
    public bool Enabled { get; set; }

    /// <summary>The metrics port: 1024 to 65535, never a main port, default 9464 (Compose <c>ORVANO_METRICS_PORT</c>).</summary>
    public int Port { get; set; } = 9464;
}

/// <summary>Checks <see cref="PrometheusOptions"/> against the main addresses; each error names its setting.</summary>
/// <param name="mainPorts">The ports of the main addresses.</param>
/// <param name="kestrelEndpoints">Whether <c>Kestrel:Endpoints</c> is set, which replaces every address, this one too.</param>
internal sealed class PrometheusOptionsValidator(IReadOnlyList<int> mainPorts, bool kestrelEndpoints) : IValidateOptions<PrometheusOptions>
{
    public ValidateOptionsResult Validate(string? name, PrometheusOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Port is < 1024 or > 65535)
        {
            return ValidateOptionsResult.Fail("The setting Telemetry:Prometheus:Port must be between 1024 and 65535.");
        }

        if (options.Enabled && kestrelEndpoints)
        {
            return ValidateOptionsResult.Fail(
                "The setting Kestrel:Endpoints cannot be used while Telemetry:Prometheus:Enabled is true: its endpoints replace every other "
                + "address, the metrics port's too. Set the main addresses with ASPNETCORE_URLS or ASPNETCORE_HTTP_PORTS instead.");
        }

        if (options.Enabled && mainPorts.Contains(options.Port))
        {
            return ValidateOptionsResult.Fail(
                $"The setting Telemetry:Prometheus:Port must differ from the main port {options.Port}: the metrics port must be one no proxy forwards to.");
        }

        return ValidateOptionsResult.Success;
    }
}
