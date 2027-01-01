// The orvano executor (spec 0053): builds and runs function code in hardened containers on per project internal
// networks, reaches Docker only through docker-guard and the socket proxy behind it (spec 0101), and is the only way out
// of a sandbox (its egress proxy). Started with the argument docker-guard, it is that guard instead.

using Microsoft.Extensions.Options;
using Orvano.Executor;
using Orvano.Executor.Api;
using Orvano.Executor.Docker;
using Orvano.Executor.Egress;
using Orvano.Executor.Guard;
using Orvano.Executor.Sandbox;

// The container health probe runs before any host is built (spec 0002, "The healthcheck argument").
if (HealthProbe.IsRequested(args))
{
    return await HealthProbe.RunAsync();
}

// The raw Docker socket must never reach this process: only the socket proxy does (spec 0053, AC-1).
if (File.Exists("/var/run/docker.sock") || Directory.Exists("/var/run/docker.sock"))
{
    await Console.Error.WriteLineAsync("The executor refuses to start: /var/run/docker.sock exists in its file system. " +
        "Mount the Docker socket only into docker-socket-proxy and set Executor:Docker:Url to docker-guard.");
    return 1;
}

// A bad setting can throw while the host is built, not only when it starts: every failure of either process ends it with
// exit code 1.
var running = false;
try
{
    // The guard in front of the socket proxy (spec 0101, AC-12): the same image, a container and a process of its own.
    if (GuardHost.IsRequested(args))
    {
        return await GuardHost.RunAsync(args[1..]);
    }

    var builder = WebApplication.CreateBuilder(args);

    builder.AddServiceDefaults();

    builder.Services.AddSingleton<IValidateOptions<ExecutorSettings>, ExecutorSettingsValidator>();
    builder.Services.AddOptions<ExecutorSettings>().BindConfiguration(ExecutorSettings.Section).ValidateOnStart();

    var settings = builder.Configuration.GetSection(ExecutorSettings.Section).Get<ExecutorSettings>() ?? new ExecutorSettings();
    var startupErrors = ExecutorSettingsValidator.Check(settings);
    if (startupErrors.Count > 0)
    {
        foreach (var error in startupErrors)
        {
            await Console.Error.WriteLineAsync(error);
        }

        return 1;
    }

    builder.WebHost.ConfigureKestrel(kestrel =>
    {
        kestrel.ListenAnyIP(settings.HttpPort);
        kestrel.Limits.MaxRequestBodySize = 1024 * 1024;

        // A site request (spec 0082, AC-9) carries its spec, env included (at most 128 KiB), as base64url in one header.
        kestrel.Limits.MaxRequestHeadersTotalSize = 512 * 1024;
        kestrel.Limits.MaxRequestLineSize = 16 * 1024;
        kestrel.AddServerHeader = false;
    });

    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddHttpClient<DockerClient>((services, http) =>
        {
            var docker = services.GetRequiredService<IOptions<ExecutorSettings>>().Value.Docker;
            http.BaseAddress = new Uri(docker.Url);
            http.Timeout = Timeout.InfiniteTimeSpan;
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
        });
    builder.Services.AddHttpClient(RunInvoker.ClientName, http => http.Timeout = Timeout.InfiniteTimeSpan)
        .ConfigurePrimaryHttpMessageHandler(RunInvoker.Handler);

    builder.Services.AddHttpClient(SiteInvoker.ClientName, http => http.Timeout = Timeout.InfiniteTimeSpan)
        .ConfigurePrimaryHttpMessageHandler(services => new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            MaxResponseHeadersLength = 128,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            MaxConnectionsPerServer = services.GetRequiredService<IOptions<ExecutorSettings>>().Value.Sandbox.MaxRequestsPerInstance,
        });
    builder.Services.AddSingleton<Naming>();
    builder.Services.AddSingleton<SiteLogBuffer>();
    builder.Services.AddSingleton<SiteInvoker>();
    builder.Services.AddSingleton<AddressMap>();
    builder.Services.AddSingleton<SandboxPolicy>();
    builder.Services.AddSingleton<DockerGate>();
    builder.Services.AddSingleton<ProjectNetworks>();
    builder.Services.AddSingleton<SandboxContainers>();
    builder.Services.AddSingleton<RunPool>();
    builder.Services.AddSingleton<ContainerDeath>();
    builder.Services.AddSingleton<RunInvoker>();
    builder.Services.AddSingleton<BuildDiskQuota>();
    builder.Services.AddSingleton<BuildRunner>();
    builder.Services.AddSingleton<Purger>();
    builder.Services.AddSingleton<ImageLookup>();
    builder.Services.AddSingleton<ExecutorMetrics>();
    builder.Services.AddSingleton<StartupCleanup>();
    builder.Services.AddHostedService(services => services.GetRequiredService<StartupCleanup>());
    builder.Services.AddSingleton<SandboxReaper>();
    builder.Services.AddHostedService(services => services.GetRequiredService<SandboxReaper>());
    builder.Services.AddHostedService<EgressProxy>();

    var app = builder.Build();

    app.UseMiddleware<AccessGuard>();
    app.Use(ControlEndpoints.ProblemsMiddleware);

    app.MapLiveness();
    app.MapControlEndpoints();

    running = true;
    await app.RunAsync();
}
#pragma warning disable CA1031 // Every failure out of the host is fatal: only the message and the exit code are left.
catch (Exception exception)
#pragma warning restore CA1031
{
    // A host that was running has logged the failure itself ("Hosting failed to start").
    return running ? StartupFailure.ExitCode : await StartupFailure.ReportAsync(exception);
}

return 0;
