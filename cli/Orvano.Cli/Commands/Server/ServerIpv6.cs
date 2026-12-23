using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Server;

/// <summary>
/// Whether this server's Docker can give the <c>client</c> network IPv6 (spec 0101, AC-4). Without it Docker hands every
/// visitor over IPv6 to Caddy as one address. Docker older than 27 needs a range written by hand, and a kernel or an
/// address pool may have no IPv6, so the CLI asks Docker itself and turns the setting off where it refuses.
/// </summary>
internal static class ServerIpv6
{
    /// <summary>The internal network made and removed for the test.</summary>
    public const string Network = "orvano-ipv6-check";

    private const string Exists = "already exists";

    /// <summary>Makes and removes one network with IPv6; when Docker refuses, prints why and that Orvano goes on without.</summary>
    public static async Task<bool> SupportedAsync(CliContext context, CancellationToken cancellationToken)
    {
        var made = await DockerChecks.RunAsync(context.Host, ["network", "create", "--internal", "--ipv6", Network], cancellationToken).ConfigureAwait(false);
        // One left by a run that was cut short was made the same way, so it answers the question too.
        if (made.Succeeded || made.Error.Contains(Exists, StringComparison.Ordinal))
        {
            await DockerChecks.RunAsync(context.Host, ["network", "rm", Network], cancellationToken).ConfigureAwait(false);
            return true;
        }

        context.Output.Notice(
            $"Docker has no IPv6 network here ({DockerChecks.FirstLine(made.Error) ?? "no reason given"}), so {ServerEnv.Ipv6}=false goes into .env. Orvano works; visitors over IPv6 all count as one address for the limits.");
        return false;
    }
}
