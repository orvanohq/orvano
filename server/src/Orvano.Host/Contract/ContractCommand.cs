using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api.Contract;

namespace Orvano.Host.Contract;

/// <summary>The outcome of reading the arguments: run normally, run the export, or stop with a usage error.</summary>
/// <param name="Options">The export to run, or null to run the server.</param>
/// <param name="ExitCode">Set when the arguments are wrong: stop with this code.</param>
internal sealed record ContractArguments(ContractExportOptions? Options, int? ExitCode);

/// <summary>
/// The host's <c>contract export [--check] [--output &lt;dir&gt;]</c> command (spec 0007, "The export command"). In
/// contract mode the host starts with a server that does nothing, no hosted service but the web host's own, no startup
/// validators, and only the placeholder settings below, so the export needs no database, no setting and no network.
/// </summary>
internal static class ContractCommand
{
    /// <summary>A database address nothing listens on. Building the middleware validates the database options; nothing connects.</summary>
    public const string PlaceholderConnectionString = "Host=127.0.0.1;Port=1;Database=orvano;Username=orvano;Password=unused";

    private const string DefaultOutput = "contract";
    private const string GenericWebHostService = "Microsoft.AspNetCore.Hosting.GenericWebHostService";

    /// <summary>Reads the arguments. Anything that starts with <c>contract</c> but is not the export command is a usage error.</summary>
    public static ContractArguments Parse(string[] args, TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(stderr);
        if (args.Length == 0 || args[0] != "contract")
        {
            return new ContractArguments(null, null);
        }

        if (args.Length < 2 || args[1] != "export")
        {
            return Usage(stderr);
        }

        var check = false;
        string? output = null;
        for (var i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--check" when !check:
                    check = true;
                    break;
                case "--output" when output is null && i + 1 < args.Length && !string.IsNullOrWhiteSpace(args[i + 1]):
                    output = args[++i];
                    break;
                default:
                    return Usage(stderr);
            }
        }

        return new ContractArguments(new ContractExportOptions(check, output ?? DefaultOutput), null);
    }

    /// <summary>The builder options of contract mode: no arguments, the app's own folder, Production.</summary>
    public static WebApplicationOptions BuilderOptions() => new()
    {
        Args = [],
        ContentRootPath = AppContext.BaseDirectory,
        EnvironmentName = Environments.Production,
    };

    /// <summary>
    /// Right after <c>CreateBuilder</c>: drops every configuration source (settings files, environment variables) and
    /// adds only the placeholders the mapping needs, so a developer's own settings cannot change the output.
    /// </summary>
    public static void UseContractConfiguration(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:orvano"] = PlaceholderConnectionString,
        });
    }

    /// <summary>
    /// After the registrations and before <c>Build</c>: a server that does nothing, no hosted service but the web
    /// host's own (which maps the endpoints), no startup validators, no logging.
    /// </summary>
    public static void Prepare(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        services.RemoveAll<IServer>();
        services.AddSingleton<IServer, SilentServer>();

        foreach (var descriptor in services.Where(d => d.ServiceType == typeof(IHostedService) && !d.IsKeyedService).ToList())
        {
            if (descriptor.ImplementationType?.FullName != GenericWebHostService)
            {
                services.Remove(descriptor);
            }
        }

        services.RemoveAll<IStartupValidator>();
        builder.Logging.ClearProviders();
    }

    /// <summary>Starts the app, runs the export, stops the app, and returns the exit code.</summary>
    public static async Task<int> RunAsync(WebApplication app, ContractExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(app);
        await app.StartAsync().ConfigureAwait(false);
        try
        {
            return await app.Services.GetRequiredService<ContractExporter>()
                .RunAsync(options, Console.Out, Console.Error, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            await app.StopAsync().ConfigureAwait(false);
        }
    }

    private static ContractArguments Usage(TextWriter stderr)
    {
        stderr.WriteLine(ContractDocument.Usage);
        return new ContractArguments(null, 2);
    }

    // Accepts the application and never listens.
    private sealed class SilentServer : IServer
    {
        public SilentServer()
        {
            Features.Set<IServerAddressesFeature>(new ServerAddressesFeature());
        }

        public IFeatureCollection Features { get; } = new FeatureCollection();

        public Task StartAsync<TContext>(IHttpApplication<TContext> application, CancellationToken cancellationToken)
            where TContext : notnull => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose()
        {
        }
    }
}
