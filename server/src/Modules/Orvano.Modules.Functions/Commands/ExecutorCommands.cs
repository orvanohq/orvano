using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Orvano.Modules.Functions.Executor;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Functions.Commands;

/// <summary>
/// <c>executor status</c> (spec 0053, AC-12): asks the executor for its status before any web host starts, prints the
/// status JSON and exits <c>0</c> when Docker is reachable and supported and the runtime is available, <c>1</c>
/// otherwise or when the executor cannot be reached, <c>2</c> on bad input. In Compose:
/// <c>docker compose exec orvano dotnet Orvano.Host.dll executor status</c>.
/// </summary>
public static class ExecutorCommands
{
    public const int Ready = 0;
    public const int NotReady = 1;
    public const int BadInput = 2;

    private const string Usage = """
        Usage:
          executor status
        """;

    /// <summary>Whether the arguments ask for an executor command.</summary>
    public static bool IsRequested(string[] args) => args is ["executor", ..];

    /// <summary>Runs the command with the host's own configuration: <c>appsettings.json</c>, then the environment.</summary>
    public static Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .Build();
        return RunAsync(args, configuration, Console.Out, Console.Error, cancellationToken);
    }

    public static async Task<int> RunAsync(string[] args, IConfiguration configuration, TextWriter output, TextWriter error,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (args is not ["executor", "status"])
        {
            await error.WriteLineAsync(Usage);
            return BadInput;
        }

        var options = configuration.GetSection(ExecutorOptions.Section).Get<ExecutorOptions>() ?? new ExecutorOptions();
        if (!ExecutorOptions.HasValidBaseUrl(options))
        {
            await error.WriteLineAsync(ExecutorOptions.InvalidBaseUrlMessage);
            return BadInput;
        }

        if (!ExecutorOptions.HasValidToken(options))
        {
            await error.WriteLineAsync(ExecutorOptions.InvalidTokenMessage);
            return BadInput;
        }

        using var http = new HttpClient(ExecutorClient.Handler());
        ExecutorClient.Configure(http, options);
        var client = new ExecutorClient(http, Microsoft.Extensions.Options.Options.Create(options));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var status = await client.GetStatusAsync(timeout.Token);
            await output.WriteLineAsync(JsonSerializer.Serialize(status, SandboxJsonContext.Default.SandboxStatus));
            if (!status.Ready)
            {
                await error.WriteLineAsync(Explain(status));
                return NotReady;
            }

            return Ready;
        }
        catch (Exception e) when (e is ExecutorUnavailableException or ExecutorProblemException or OperationCanceledException or JsonException)
        {
            await error.WriteLineAsync($"The executor did not answer the status check: {e.Message}");
            return NotReady;
        }
    }

    private static string Explain(SandboxStatus status) =>
        !status.Docker.Reachable ? "The executor cannot reach Docker through the socket proxy."
        : !status.Docker.Supported ? $"Docker {status.Docker.EngineVersion} is too old: the sandbox needs Docker Engine 25.0.5 or newer."
        : $"Docker does not have the runtime {status.Runtime.Name}. Install it or set Executor:Sandbox:Runtime back to runc.";
}
