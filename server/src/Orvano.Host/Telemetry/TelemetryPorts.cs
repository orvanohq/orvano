namespace Orvano.Host.Telemetry;

/// <summary>
/// The addresses the host listens on with the metrics port added (spec 0093, AC-1 and AC-4). The main addresses stay
/// exactly as configured: <c>urls</c> (the key of <c>ASPNETCORE_URLS</c> and <c>DOTNET_URLS</c>), else <c>http_ports</c>
/// and <c>https_ports</c>, else Kestrel's own default. The metrics address listens on every interface only inside a
/// container; a bare metal run keeps it on loopback.
/// </summary>
internal static class TelemetryPorts
{
    /// <summary>Kestrel's address when nothing is configured.</summary>
    public const string KestrelDefault = "http://localhost:5000";

    /// <summary>The main addresses, as the host would bind them without this feature.</summary>
    public static IReadOnlyList<string> MainAddresses(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (Split(configuration["urls"]) is { Count: > 0 } urls)
        {
            return urls;
        }

        var addresses = new List<string>();
        addresses.AddRange(Split(configuration["http_ports"]).Select(port => $"http://*:{port}"));
        addresses.AddRange(Split(configuration["https_ports"]).Select(port => $"https://*:{port}"));
        return addresses.Count > 0 ? addresses : [KestrelDefault];
    }

    /// <summary>The metrics address: every interface inside a container, loopback otherwise.</summary>
    public static string MetricsAddress(int port, bool inContainer) =>
        inContainer ? $"http://*:{port}" : $"http://localhost:{port}";

    /// <summary>The ports of <paramref name="addresses"/>: a Unix socket or a port of 0 gives none.</summary>
    public static IReadOnlyList<int> Ports(IEnumerable<string> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        var ports = new List<int>();
        foreach (var address in addresses)
        {
            try
            {
                var binding = BindingAddress.Parse(address);
                if (!binding.IsNamedPipe && !binding.IsUnixPipe && binding.Port > 0)
                {
                    ports.Add(binding.Port);
                }
            }
            catch (FormatException)
            {
                // Kestrel refuses the address itself, naming it.
            }
        }

        return ports;
    }

    /// <summary>Whether this process runs in a container, as the .NET images say.</summary>
    public static bool InContainer() =>
        string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase);

    private static List<string> Split(string? value) =>
        string.IsNullOrWhiteSpace(value) ? [] : [.. value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
}
