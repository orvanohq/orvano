using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// The telemetry settings both processes share (spec 0093, AC-7 and AC-8), read from the same configuration keys the
/// OpenTelemetry SDK reads (environment variables included) and validated at startup.
/// </summary>
public sealed class TelemetryOptions
{
    /// <summary>The configuration key of the OTLP endpoint; empty turns export off.</summary>
    public const string EndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";

    /// <summary>The configuration key of the OTLP protocol.</summary>
    public const string ProtocolKey = "OTEL_EXPORTER_OTLP_PROTOCOL";

    /// <summary>The configuration key of the per instrument series limit.</summary>
    public const string CardinalityLimitKey = "Telemetry:Metrics:CardinalityLimit";

    /// <summary>The series limit when none is set.</summary>
    public const int DefaultCardinalityLimit = 2_000;

    /// <summary>The OTLP endpoint, or empty when export is off.</summary>
    public string? Endpoint { get; set; }

    /// <summary>The OTLP protocol: <c>grpc</c>, <c>http/protobuf</c>, or empty for the SDK's default.</summary>
    public string? Protocol { get; set; }

    /// <summary>The raw series limit as configured; <see cref="CardinalityLimit"/> is its value.</summary>
    public string? CardinalityLimitText { get; set; }

    /// <summary>
    /// The series limit per instrument: 100 to 100,000, default 2,000. A value out of range reads as the default here,
    /// so the provider still builds, and fails validation at startup.
    /// </summary>
    public int CardinalityLimit => ParseLimit(CardinalityLimitText) is { } limit and >= 100 and <= 100_000 ? limit : DefaultCardinalityLimit;

    /// <summary>Whether an OTLP endpoint is set.</summary>
    public bool ExportsOtlp => !string.IsNullOrWhiteSpace(Endpoint);

    /// <summary>Reads the settings from <paramref name="configuration"/>.</summary>
    public static TelemetryOptions From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new TelemetryOptions();
        options.Bind(configuration);
        return options;
    }

    /// <summary>Copies the settings from <paramref name="configuration"/> into this instance.</summary>
    public void Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        Endpoint = configuration[EndpointKey];
        Protocol = configuration[ProtocolKey];
        CardinalityLimitText = configuration[CardinalityLimitKey];
    }

    internal static int? ParseLimit(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null
        : int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value
        : -1;
}

/// <summary>Checks <see cref="TelemetryOptions"/>; each error names its setting.</summary>
internal sealed class TelemetryOptionsValidator : IValidateOptions<TelemetryOptions>
{
    public ValidateOptionsResult Validate(string? name, TelemetryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        if (options.ExportsOtlp
            && (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpoint) || (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps) || string.IsNullOrEmpty(endpoint.Host)))
        {
            errors.Add($"The setting {TelemetryOptions.EndpointKey} must be an absolute http or https URL, such as http://collector:4317.");
        }

        if (!string.IsNullOrWhiteSpace(options.Protocol) && options.Protocol is not ("grpc" or "http/protobuf"))
        {
            errors.Add($"The setting {TelemetryOptions.ProtocolKey} must be grpc or http/protobuf.");
        }

        if (TelemetryOptions.ParseLimit(options.CardinalityLimitText) is { } limit && limit is < 100 or > 100_000)
        {
            errors.Add($"The setting {TelemetryOptions.CardinalityLimitKey} must be a whole number between 100 and 100000.");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
