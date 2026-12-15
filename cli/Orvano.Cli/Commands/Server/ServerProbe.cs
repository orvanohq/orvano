using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Server;

/// <summary>
/// The checks of spec 0089, AC-7, in their order (the host, the folder, Docker, then on a fresh install the leftover
/// state and the ports), and the warnings that never stop the run. Everything it reads comes through
/// <see cref="CliHost"/> seams.
/// </summary>
internal sealed class ServerProbe(CliContext context, ServerFolder folder)
{
    public const int MinimumCpus = 2;
    public const long MinimumMemory = 3584L * 1024 * 1024;
    public const long MinimumFree = 10L * 1024 * 1024 * 1024;
    public const string Project = "orvano";

    /// <summary>The default sandbox pool of spec 0053, which a machine's own network must not overlap.</summary>
    private static readonly (uint Network, uint Mask) SandboxPool = (0x0AD50000, 0xFFFF0000);

    private CliHost Host => context.Host;

    public List<string> Warnings { get; } = [];

    public async Task CheckAsync(bool fresh, CancellationToken cancellationToken)
    {
        if (Host.Os != "linux")
        {
            throw CliErrors.ServerUnsupported(Host.Os);
        }

        folder.RefuseLinks();
        if (!folder.CanWrite())
        {
            var error = CliErrors.ServerNeedsRoot(folder.Dir);
            if (!context.DryRun)
            {
                throw error;
            }

            Warnings.Add($"{error.Detail} The run itself needs root: {error.Hint}");
        }

        await DockerChecks.CheckAsync(Host, "orvano server init", server: true, cancellationToken).ConfigureAwait(false);

        if (fresh)
        {
            if (await HoldsProjectAsync(cancellationToken).ConfigureAwait(false))
            {
                throw CliErrors.ServerStateExists(folder.Dir);
            }

            foreach (var port in new[] { 80, 443 })
            {
                if (!Host.CanBind(port, false))
                {
                    throw CliErrors.ServerPortInUse(port);
                }
            }

            if (!Host.CanBind(443, true))
            {
                Warnings.Add("UDP port 443 is in use, so HTTP/3 stays off. HTTPS over TCP works as usual.");
            }
        }

        await WarnAboutMachineAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Whether Docker holds a container or volume of the Compose project <c>orvano</c> (AC-7).</summary>
    private async Task<bool> HoldsProjectAsync(CancellationToken cancellationToken)
    {
        var label = $"label=com.docker.compose.project={Project}";
        var containers = await DockerChecks.RunAsync(Host, ["ps", "--all", "--quiet", "--filter", label], cancellationToken).ConfigureAwait(false);
        var volumes = await DockerChecks.RunAsync(Host, ["volume", "ls", "--quiet", "--filter", label], cancellationToken).ConfigureAwait(false);
        if (!containers.Succeeded || !volumes.Succeeded)
        {
            throw CliErrors.DockerUnavailable($"Docker could not list its containers and volumes: {DockerChecks.FirstLine(containers.Error + volumes.Error) ?? "no reason given"}.");
        }

        return containers.Output.Trim().Length > 0 || volumes.Output.Trim().Length > 0;
    }

    private async Task WarnAboutMachineAsync(CancellationToken cancellationToken)
    {
        if (Host.ProcessorCount < MinimumCpus)
        {
            Warnings.Add($"This machine has {Host.ProcessorCount} CPU; Orvano is sized for {MinimumCpus} or more.");
        }

        if (Host.MemoryBytes() is { } memory && memory < MinimumMemory)
        {
            Warnings.Add($"This machine has {Gib(memory)} GiB of memory; Orvano is sized for 4 GiB or more.");
        }

        if (Host.FreeBytes(folder.NearestExisting()) is { } free && free < MinimumFree)
        {
            Warnings.Add($"Only {Gib(free)} GiB is free under {folder.NearestExisting()}; keep 10 GiB or more free for the database and backups.");
        }

        var root = await DockerChecks.RunAsync(Host, ["info", "--format", "{{.DockerRootDir}}"], cancellationToken).ConfigureAwait(false);
        if (root.Succeeded && root.Output.Trim() is { Length: > 0 } dockerRoot && Directory.Exists(dockerRoot)
            && Host.FreeBytes(dockerRoot) is { } dockerFree && dockerFree < MinimumFree)
        {
            Warnings.Add($"Only {Gib(dockerFree)} GiB is free under Docker's data folder {dockerRoot}; images, volumes and function builds need 10 GiB or more.");
        }

        if (Host.InterfaceAddresses().Any(InSandboxPool))
        {
            Warnings.Add("A network of this machine lies in 10.213.0.0/16, the pool Orvano's function sandboxes take networks from. Set ORVANO_SANDBOX_SUBNET_POOL in .env to a free range, then run orvano server init again.");
        }
    }

    public static bool InSandboxPool(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        var value = ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
        return (value & SandboxPool.Mask) == SandboxPool.Network;
    }

    private static string Gib(long bytes) => (bytes / (1024.0 * 1024 * 1024)).ToString("0.#", CultureInfo.InvariantCulture);
}
