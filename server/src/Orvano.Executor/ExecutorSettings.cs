using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Orvano.Executor.Egress;
using Orvano.Executor.Sandbox;
using Orvano.Wire.Functions;

namespace Orvano.Executor;

/// <summary>
/// Every executor setting (spec 0053, Configuration required), bound from the <c>Executor</c> section and checked at
/// startup by <see cref="ExecutorSettingsValidator"/>; a bad value stops the process with exit code 1 naming it.
/// </summary>
internal sealed class ExecutorSettings
{
    public const string Section = "Executor";

    /// <summary>The shared secret <c>orvano</c> sends as a bearer token, 32 characters or more.</summary>
    public string? Token { get; set; }

    /// <summary>The port of the control API.</summary>
    public int HttpPort { get; set; } = 8080;

    public DockerSettings Docker { get; set; } = new();

    public SandboxSettings Sandbox { get; set; } = new();

    public BuildSettings Builds { get; set; } = new();

    public EgressSettings Egress { get; set; } = new();
}

internal sealed class DockerSettings
{
    /// <summary><c>docker-guard</c> (spec 0101, AC-12), an absolute <c>http</c> or <c>https</c> address. Never a socket path.</summary>
    public string Url { get; set; } = "http://docker-guard:2375";

    /// <summary>How long one Docker call may take (pulls and waits excepted).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
}

internal sealed class SandboxSettings
{
    public string Instance { get; set; } = "main";

    public string Runtime { get; set; } = "runc";

    public string SubnetPool { get; set; } = "10.213.0.0/16";

    public int SubnetPrefix { get; set; } = 24;

    public int MaxContainers { get; set; } = 50;

    public int MaxContainersPerProject { get; set; } = 10;

    public int MaxTotalMemoryMb { get; set; } = 4096;

    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan ReaperInterval { get; set; } = TimeSpan.FromSeconds(30);

    public int MaxMemoryMb { get; set; } = 2048;

    public double MaxCpus { get; set; } = 2;

    public int PidsLimit { get; set; } = 256;

    public int TmpSizeMb { get; set; } = 64;

    public int MaxBodyBytes { get; set; } = 6 * 1024 * 1024;

    /// <summary>How long a call waits for its end markers after the answer, or for its log stream to end (spec 0062, AC-12): 50 ms to 10 seconds.</summary>
    public TimeSpan LogSettleTimeout { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Log text one call keeps (spec 0062, AC-12): 1 KiB to 1 MiB; lines past it count as dropped.</summary>
    public int MaxCallLogBytes { get; set; } = 64 * 1024;

    /// <summary>Longest log line kept whole (spec 0062, AC-12): 256 bytes to 64 KiB; a longer line is cut.</summary>
    public int MaxLogLineBytes { get; set; } = 8 * 1024;

    /// <summary>How long a site instance with nothing in flight stays before the reaper stops it (spec 0082, AC-10): 1 minute to 24 hours.</summary>
    public TimeSpan SiteIdleTimeout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>The most a site request may ask for <c>requests_per_instance</c> (spec 0082, AC-9): 1 to 1,000.</summary>
    public int MaxRequestsPerInstance { get; set; } = 256;

    /// <summary>The most a site request may ask for <c>max_body_bytes</c> (spec 0082, AC-9): 1 MiB to 1 GiB.</summary>
    public long MaxSiteBodyBytes { get; set; } = 100L * 1024 * 1024;

    /// <summary>The most a site request may ask for <c>max_duration_ms</c> (spec 0082, AC-9): 1 minute to 24 hours.</summary>
    public TimeSpan MaxSiteDuration { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How long a site instance serves new requests before it drains (spec 0082, AC-10): 10 minutes to 7 days.</summary>
    public TimeSpan SiteMaxLifetime { get; set; } = TimeSpan.FromHours(6);

    /// <summary>How long the readiness probe after a head timeout waits (spec 0082, AC-10): 500 ms to 30 seconds.</summary>
    public TimeSpan SiteProbeTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Site log lines the drain buffer holds in all (spec 0082, AC-12): 100 to 1,000,000.</summary>
    public int SiteLogBufferLines { get; set; } = 10_000;

    /// <summary>Site log lines the drain buffer holds per project (spec 0082, AC-12): 1 to <see cref="SiteLogBufferLines"/>.</summary>
    public int SiteLogLinesPerProject { get; set; } = 2_000;

    /// <summary>The executor's own container, to join project networks. Empty means the <c>HOSTNAME</c> variable.</summary>
    public string? SelfContainer { get; set; }
}

internal sealed class BuildSettings
{
    /// <summary>
    /// Comma separated exact image references (Compose <c>ORVANO_BUILD_BASE_IMAGES</c>). Empty allows exactly the three
    /// runtime images in <see cref="RuntimeRegistry"/> at this release's version (spec 0055, AC-1); set, it replaces them.
    /// </summary>
    public string BaseImages { get; set; } = "";

    /// <summary>Where the runtime images come from (Compose <c>ORVANO_RUNTIME_REGISTRY</c>), with no port and no tag.</summary>
    public string RuntimeRegistry { get; set; } = FunctionRuntimes.DefaultRegistry;

    public IReadOnlyList<string> BaseImageList =>
        CommaList.Split(BaseImages) is { Count: > 0 } set ? set : FunctionRuntimes.References(RuntimeRegistry);

    public int MemoryMb { get; set; } = 1024;

    public double Cpus { get; set; } = 1;

    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(10);

    public int MaxMemoryMb { get; set; } = 4096;

    public double MaxCpus { get; set; } = 4;

    public TimeSpan MaxTimeout { get; set; } = TimeSpan.FromMinutes(30);

    public int PidsLimit { get; set; } = 1024;

    public int TmpSizeMb { get; set; } = 512;

    public int MaxConcurrent { get; set; } = 2;

    public int MaxSourceMb { get; set; } = 256;

    public int MaxSourceEntries { get; set; } = 50_000;

    /// <summary>The most a build may write to its disk; no single file may pass it either.</summary>
    public int MaxDiskMb { get; set; } = 2048;

    /// <summary>
    /// Whether Docker holds a build to <see cref="MaxDiskMb"/> (spec 0101, Compose <c>ORVANO_BUILD_DISK_QUOTA</c>):
    /// <c>auto</c> where its storage driver can, <c>required</c> to refuse builds where it cannot, <c>off</c> never.
    /// </summary>
    public string DiskQuota { get; set; } = BuildDiskQuota.Auto;

    public int MaxLogBytes { get; set; } = 5 * 1024 * 1024;

    /// <summary>How often a running build's writable layer is measured.</summary>
    public TimeSpan DiskCheckInterval { get; set; } = TimeSpan.FromSeconds(5);
}

internal sealed class EgressSettings
{
    public int Port { get; set; } = 3128;

    // Comma separated strings, not lists: the configuration binder appends to a list's defaults instead of replacing
    // them, which would keep "*" in RunHosts whatever the operator sets.

    /// <summary>Host patterns runs may reach (Compose <c>ORVANO_EGRESS_RUN_HOSTS</c>).</summary>
    public string RunHosts { get; set; } = "*";

    /// <summary>Host patterns builds may reach (Compose <c>ORVANO_EGRESS_BUILD_HOSTS</c>).</summary>
    public string BuildHosts { get; set; } = "registry.npmjs.org,pub.dev,storage.googleapis.com,api.nuget.org,globalcdn.nuget.org,fonts.googleapis.com,fonts.gstatic.com";

    /// <summary>Destination ports.</summary>
    public string Ports { get; set; } = "80,443";

    /// <summary>CIDRs of the operator's own networks functions may reach (Compose <c>ORVANO_EGRESS_ALLOW_PRIVATE</c>).</summary>
    public string AllowPrivate { get; set; } = "";

    public IReadOnlyList<string> RunHostList => CommaList.Split(RunHosts);

    public IReadOnlyList<string> BuildHostList => CommaList.Split(BuildHosts);

    public IReadOnlyList<string> AllowPrivateList => CommaList.Split(AllowPrivate);

    /// <summary>The ports, or an empty list when one is not a number from 1 to 65535.</summary>
    public IReadOnlyList<int> PortList
    {
        get
        {
            var ports = new List<int>();
            foreach (var item in CommaList.Split(Ports))
            {
                if (!int.TryParse(item, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port) ||
                    port is < 1 or > 65535)
                {
                    return [];
                }

                ports.Add(port);
            }

            return ports;
        }
    }

    public int MaxTunnelsPerProject { get; set; } = 64;

    public int MaxTunnels { get; set; } = 1024;

    public TimeSpan MaxTunnelLifetime { get; set; } = TimeSpan.FromMinutes(30);

    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The host name a run container reaches orvano's API at (spec 0062, AC-16). Default <c>orvano.internal</c>.</summary>
    public string ApiHost { get; set; } = "orvano.internal";

    /// <summary>Where the API route sends: an absolute <c>http</c> URL with no path (Compose: <c>http://orvano:8080</c>). Empty turns the route off.</summary>
    public string ApiUpstream { get; set; } = "";

    /// <summary>The parsed <see cref="ApiUpstream"/>, or null when the route is off.</summary>
    public Uri? ApiUpstreamUri => string.IsNullOrWhiteSpace(ApiUpstream) ? null : new Uri(ApiUpstream, UriKind.Absolute);
}

/// <summary>Checks every setting; each failure names the setting so the operator can find it.</summary>
internal sealed partial class ExecutorSettingsValidator : IValidateOptions<ExecutorSettings>
{
    public ValidateOptionsResult Validate(string? name, ExecutorSettings options)
    {
        var errors = Check(options);
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    // docker-guard lets through no other network (spec 0101, AC-12).
    private static readonly IPNetwork[] PrivateRanges =
        [IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16")];

    public static List<string> Check(ExecutorSettings o)
    {
        var errors = new List<string>();
        void Need(bool ok, string setting, string rule)
        {
            if (!ok)
            {
                errors.Add($"The setting Executor:{setting} {rule}.");
            }
        }

        Need(o.Token is { Length: >= 32 } && !o.Token.Any(char.IsWhiteSpace), "Token",
            "is required and must be at least 32 characters with no spaces (Compose: ORVANO_EXECUTOR_TOKEN; make one with openssl rand -base64 32)");
        Need(o.HttpPort is > 0 and <= 65535, "HttpPort", "must be a port from 1 to 65535");
        Need(Uri.TryCreate(o.Docker.Url, UriKind.Absolute, out var docker)
             && (docker.Scheme == Uri.UriSchemeHttp || docker.Scheme == Uri.UriSchemeHttps)
             && docker.AbsolutePath == "/" && string.IsNullOrEmpty(docker.Query),
            "Docker:Url", "must be an absolute http or https address of docker-guard, such as http://docker-guard:2375; a unix socket path is never allowed");
        Need(o.Docker.Timeout >= TimeSpan.FromSeconds(1) && o.Docker.Timeout <= TimeSpan.FromMinutes(5), "Docker:Timeout", "must be from 1 second to 5 minutes");

        var s = o.Sandbox;
        Need(InstanceText().IsMatch(s.Instance ?? ""), "Sandbox:Instance", "must be 1 to 16 characters of a to z and 0 to 9");
        Need(RuntimeText().IsMatch(s.Runtime ?? ""), "Sandbox:Runtime", "must be a Docker runtime name such as runc or runsc");
        var poolOk = SubnetPool.TryParse(s.SubnetPool, out var pool);
        Need(poolOk, "Sandbox:SubnetPool", "must be an IPv4 network in CIDR form, such as 10.213.0.0/16");
        Need(s.SubnetPrefix is >= 24 and <= 28, "Sandbox:SubnetPrefix", "must be from 24 to 28");
        if (poolOk)
        {
            Need(s.SubnetPrefix > pool!.PrefixLength, "Sandbox:SubnetPrefix", $"must be longer than the pool's prefix (/{pool.PrefixLength})");
            Need(PrivateRanges.Any(range => range.PrefixLength <= pool!.PrefixLength && range.Contains(pool.Network.BaseAddress)),
                "Sandbox:SubnetPool", "must lie inside a private range: 10.0.0.0/8, 172.16.0.0/12 or 192.168.0.0/16");
        }

        Need(s.MaxContainers is >= 1 and <= 10_000, "Sandbox:MaxContainers", "must be from 1 to 10000");
        Need(s.MaxContainersPerProject >= 1 && s.MaxContainersPerProject <= s.MaxContainers, "Sandbox:MaxContainersPerProject",
            "must be from 1 to Sandbox:MaxContainers");
        Need(s.MaxMemoryMb is >= 64 and <= 65_536, "Sandbox:MaxMemoryMb", "must be from 64 to 65536");
        Need(s.MaxTotalMemoryMb >= s.MaxMemoryMb && s.MaxTotalMemoryMb <= 1_048_576, "Sandbox:MaxTotalMemoryMb",
            "must be at least Sandbox:MaxMemoryMb and at most 1048576");
        Need(s.MaxCpus is >= 0.1 and <= 64, "Sandbox:MaxCpus", "must be from 0.1 to 64");
        Need(s.IdleTimeout >= TimeSpan.FromSeconds(5) && s.IdleTimeout <= TimeSpan.FromHours(24), "Sandbox:IdleTimeout", "must be from 5 seconds to 24 hours");
        Need(s.StartTimeout >= TimeSpan.FromSeconds(1) && s.StartTimeout <= TimeSpan.FromMinutes(5), "Sandbox:StartTimeout", "must be from 1 second to 5 minutes");
        Need(s.ReaperInterval >= TimeSpan.FromSeconds(1) && s.ReaperInterval <= TimeSpan.FromMinutes(10), "Sandbox:ReaperInterval", "must be from 1 second to 10 minutes");
        Need(s.PidsLimit is >= 16 and <= 65_536, "Sandbox:PidsLimit", "must be from 16 to 65536");
        Need(s.TmpSizeMb is >= 1 and <= 65_536, "Sandbox:TmpSizeMb", "must be from 1 to 65536");
        Need(s.MaxBodyBytes is >= 1024 and <= 64 * 1024 * 1024, "Sandbox:MaxBodyBytes", "must be from 1024 to 67108864");
        Need(s.LogSettleTimeout >= TimeSpan.FromMilliseconds(50) && s.LogSettleTimeout <= TimeSpan.FromSeconds(10), "Sandbox:LogSettleTimeout",
            "must be from 50 milliseconds to 10 seconds");
        Need(s.MaxCallLogBytes is >= 1024 and <= 1024 * 1024, "Sandbox:MaxCallLogBytes", "must be from 1024 to 1048576");
        Need(s.MaxLogLineBytes >= 256 && s.MaxLogLineBytes <= 64 * 1024 && s.MaxLogLineBytes <= s.MaxCallLogBytes, "Sandbox:MaxLogLineBytes",
            "must be from 256 to 65536 and at most Sandbox:MaxCallLogBytes");
        Need(s.SiteIdleTimeout >= TimeSpan.FromMinutes(1) && s.SiteIdleTimeout <= TimeSpan.FromHours(24), "Sandbox:SiteIdleTimeout",
            "must be from 1 minute to 24 hours");
        Need(s.MaxRequestsPerInstance is >= 1 and <= 1000, "Sandbox:MaxRequestsPerInstance", "must be from 1 to 1000");
        Need(s.MaxSiteBodyBytes is >= 1024 * 1024 and <= 1024L * 1024 * 1024, "Sandbox:MaxSiteBodyBytes", "must be from 1048576 to 1073741824");
        Need(s.MaxSiteDuration >= TimeSpan.FromMinutes(1) && s.MaxSiteDuration <= TimeSpan.FromHours(24), "Sandbox:MaxSiteDuration",
            "must be from 1 minute to 24 hours");
        Need(s.SiteMaxLifetime >= TimeSpan.FromMinutes(10) && s.SiteMaxLifetime <= TimeSpan.FromDays(7), "Sandbox:SiteMaxLifetime",
            "must be from 10 minutes to 7 days");
        Need(s.SiteProbeTimeout >= TimeSpan.FromMilliseconds(500) && s.SiteProbeTimeout <= TimeSpan.FromSeconds(30), "Sandbox:SiteProbeTimeout",
            "must be from 500 milliseconds to 30 seconds");
        Need(s.SiteLogBufferLines is >= 100 and <= 1_000_000, "Sandbox:SiteLogBufferLines", "must be from 100 to 1000000");
        Need(s.SiteLogLinesPerProject >= 1 && s.SiteLogLinesPerProject <= s.SiteLogBufferLines, "Sandbox:SiteLogLinesPerProject",
            "must be from 1 to Sandbox:SiteLogBufferLines");

        var b = o.Builds;
        Need(FunctionRuntimes.IsValidRegistry(b.RuntimeRegistry), "Builds:RuntimeRegistry",
            "must be lowercase registry and path components such as ghcr.io/orvanohq, with no port and no tag");
        Need(CommaList.Split(b.BaseImages).All(i => ImageReference.IsValid(i)), "Builds:BaseImages", "must hold exact image references such as node:22-alpine");
        Need(b.MaxMemoryMb is >= 64 and <= 65_536, "Builds:MaxMemoryMb", "must be from 64 to 65536");
        Need(b.MemoryMb >= 64 && b.MemoryMb <= b.MaxMemoryMb, "Builds:MemoryMb", "must be from 64 to Builds:MaxMemoryMb");
        Need(b.MaxCpus is >= 0.1 and <= 64, "Builds:MaxCpus", "must be from 0.1 to 64");
        Need(b.Cpus >= 0.1 && b.Cpus <= b.MaxCpus, "Builds:Cpus", "must be from 0.1 to Builds:MaxCpus");
        Need(b.MaxTimeout >= TimeSpan.FromSeconds(1) && b.MaxTimeout <= TimeSpan.FromHours(6), "Builds:MaxTimeout", "must be from 1 second to 6 hours");
        Need(b.Timeout >= TimeSpan.FromSeconds(1) && b.Timeout <= b.MaxTimeout, "Builds:Timeout", "must be from 1 second to Builds:MaxTimeout");
        Need(b.PidsLimit is >= 16 and <= 65_536, "Builds:PidsLimit", "must be from 16 to 65536");
        Need(b.TmpSizeMb is >= 1 and <= 65_536, "Builds:TmpSizeMb", "must be from 1 to 65536");
        Need(b.MaxConcurrent is >= 1 and <= 64, "Builds:MaxConcurrent", "must be from 1 to 64");
        Need(b.MaxSourceMb is >= 1 and <= 4096, "Builds:MaxSourceMb", "must be from 1 to 4096");
        Need(b.MaxSourceEntries is >= 1 and <= 1_000_000, "Builds:MaxSourceEntries", "must be from 1 to 1000000");
        Need(b.MaxDiskMb is >= 16 and <= 1_048_576, "Builds:MaxDiskMb", "must be from 16 to 1048576");
        Need(b.DiskQuota is BuildDiskQuota.Auto or BuildDiskQuota.Required or BuildDiskQuota.Off, "Builds:DiskQuota",
            "must be auto, required or off (Compose: ORVANO_BUILD_DISK_QUOTA)");
        Need(b.MaxLogBytes is >= 1024 and <= 1024 * 1024 * 1024, "Builds:MaxLogBytes", "must be from 1024 to 1073741824");
        Need(b.DiskCheckInterval >= TimeSpan.FromMilliseconds(500) && b.DiskCheckInterval <= TimeSpan.FromMinutes(1), "Builds:DiskCheckInterval",
            "must be from 0.5 seconds to 1 minute");

        if (poolOk && s.SubnetPrefix is >= 24 and <= 28)
        {
            // Every address of a project network but the network address, the broadcast address, .1 (Docker's gateway) and the
            // executor's .2. Limits one above it were always accepted and still are: the container too many is answered busy.
            var usable = (1L << (32 - s.SubnetPrefix)) - 4;
            Need(usable + 1 >= s.MaxContainersPerProject + b.MaxConcurrent, "Sandbox:SubnetPrefix",
                $"leaves {usable.ToString(CultureInfo.InvariantCulture)} addresses per project network, fewer than Sandbox:MaxContainersPerProject plus Builds:MaxConcurrent");
        }

        var e = o.Egress;
        Need(e.Port is > 0 and <= 65535 && e.Port != o.HttpPort, "Egress:Port", "must be a port from 1 to 65535 other than Executor:HttpPort");
        Need(e.RunHostList.All(HostPattern.IsValid), "Egress:RunHosts", "must hold host patterns: a host name, *.example.com or *");
        Need(e.BuildHostList.All(HostPattern.IsValid), "Egress:BuildHosts", "must hold host patterns: a host name, *.example.com or *");
        Need(e.PortList.Count > 0, "Egress:Ports", "must be a comma separated list of ports from 1 to 65535");
        Need(e.AllowPrivateList.All(c => IPNetwork.TryParse(c, out _)), "Egress:AllowPrivate", "must hold networks in CIDR form, such as 192.168.10.0/24");
        Need(e.MaxTunnelsPerProject >= 1 && e.MaxTunnelsPerProject <= e.MaxTunnels, "Egress:MaxTunnelsPerProject", "must be from 1 to Egress:MaxTunnels");
        Need(e.MaxTunnels is >= 1 and <= 100_000, "Egress:MaxTunnels", "must be from 1 to 100000");
        Need(e.MaxTunnelLifetime >= TimeSpan.FromSeconds(10) && e.MaxTunnelLifetime <= TimeSpan.FromHours(24), "Egress:MaxTunnelLifetime",
            "must be from 10 seconds to 24 hours");
        Need(e.IdleTimeout >= TimeSpan.FromSeconds(1) && e.IdleTimeout <= TimeSpan.FromHours(1), "Egress:IdleTimeout", "must be from 1 second to 1 hour");
        Need(EgressHost.Normalize(e.ApiHost ?? "", out var apiNumeric) is { } apiHost && !apiNumeric && apiHost == e.ApiHost && !IPAddress.TryParse(apiHost.Trim('[', ']'), out _),
            "Egress:ApiHost", "must be a lowercase host name such as orvano.internal, with no trailing dot");
        Need(string.IsNullOrWhiteSpace(e.ApiUpstream)
             || (Uri.TryCreate(e.ApiUpstream, UriKind.Absolute, out var upstream) && upstream.Scheme == Uri.UriSchemeHttp && upstream.AbsolutePath == "/"
                 && string.IsNullOrEmpty(upstream.Query) && string.IsNullOrEmpty(upstream.UserInfo) && string.IsNullOrEmpty(upstream.Fragment)),
            "Egress:ApiUpstream", "must be empty (the API route off) or an absolute http URL with no path, such as http://orvano:8080 (Compose: ORVANO_EXECUTOR_API_UPSTREAM)");

        return errors;
    }

    [GeneratedRegex("^[a-z0-9]{1,16}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex InstanceText();

    [GeneratedRegex("^[a-z0-9][a-z0-9_.-]{0,63}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex RuntimeText();
}

/// <summary>The image reference grammar of the socket proxy allowlist (spec 0053, <c>R</c>).</summary>
internal static partial class ImageReference
{
    public static bool IsValid(string? reference) => reference is { Length: <= 512 } && Grammar().IsMatch(reference);

    [GeneratedRegex(
        "^[a-z0-9]+([._-][a-z0-9]+)*(/[a-z0-9]+([._-][a-z0-9]+)*)*(:[A-Za-z0-9_][A-Za-z0-9_.-]{0,127})?(@sha256:[a-f0-9]{64})?\\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Grammar();
}

/// <summary>Splits a comma separated setting, trimming each item and dropping empty ones.</summary>
internal static class CommaList
{
    public static IReadOnlyList<string> Split(string? value) =>
        string.IsNullOrWhiteSpace(value) ? [] : value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
