// The orvano host. It wires every module into one process.
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Orvano.Host.ConsoleFiles;
using Orvano.Host.Contract;
using Orvano.Host.Telemetry;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Redaction;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Setup;
using Orvano.Infrastructure.Updates;
using Orvano.Modules.Ai;
using Orvano.Modules.Auth;
using Orvano.Modules.Backups;
using Orvano.Modules.Database;
using Orvano.Modules.Email;
using Orvano.Modules.Functions;
using Orvano.Modules.Functions.Commands;
using Orvano.Modules.GitHub;
using Orvano.Modules.Logs;
using Orvano.Modules.Projects;
using Orvano.Modules.Realtime;
using Orvano.Modules.Sites;
using Orvano.Modules.Storage;
using Orvano.Modules.Usage;
using Orvano.Modules.Webhooks;

// The container health probe runs before any host is built (spec 0002, "The healthcheck argument").
if (HealthProbe.IsRequested(args))
{
    return await HealthProbe.RunAsync();
}

// "account reset-password" and "account list" run against the database and exit, with no web host (spec 0010).
if (Orvano.Modules.Auth.Commands.AccountCommands.IsRequested(args))
{
    return await Orvano.Modules.Auth.Commands.AccountCommands.RunAsync(args, CancellationToken.None);
}

// "executor status" asks the executor whether it can build and run, prints the answer and exits (spec 0053).
if (ExecutorCommands.IsRequested(args))
{
    return await ExecutorCommands.RunAsync(args, CancellationToken.None);
}

// "contract export" writes the contract files and exits (spec 0007, "The export command").
var contract = ContractCommand.Parse(args, Console.Error);
if (contract.ExitCode is { } usageError)
{
    return usageError;
}

// From here on nothing may leave this try: a bad setting can throw while the host is built and while endpoints are
// mapped, not only when it starts, and every one of them must end the process with exit code 1.
var running = false;
try
{
    // "backup create|list|verify|restore" build every service, start none, run one command and exit (spec 0092, AC-14).
    var backupCommand = Orvano.Modules.Backups.Commands.BackupCommands.IsRequested(args);
    var builder = backupCommand ? WebApplication.CreateBuilder(new WebApplicationOptions())
        : contract.Options is null ? WebApplication.CreateBuilder(args) : WebApplication.CreateBuilder(ContractCommand.BuilderOptions());

    // A restore that did not finish keeps orvano from starting on a half restored database (spec 0092, AC-15).
    if (!backupCommand && contract.Options is null && Orvano.Modules.Backups.Commands.BackupCommands.RestoreUnfinished(builder.Configuration) is { } unfinished)
    {
        await Console.Error.WriteLineAsync(unfinished);
        return 1;
    }
    if (contract.Options is not null)
    {
        ContractCommand.UseContractConfiguration(builder);
    }

    // Spec 0093: exported log records pass the credential patterns and the email pattern; the optional metrics port.
    builder.AddServiceDefaults(TelemetryText.Redact);
    builder.AddOrvanoMetricsPort();
    if (backupCommand)
    {
        // The backup commands print JSON lines on stdout for the CLI; every log line goes to stderr.
        builder.Services.Configure<Microsoft.Extensions.Logging.Console.ConsoleLoggerOptions>(console => console.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.AddFilter("Npgsql", LogLevel.Warning);
    }

    // The database comes first: its startup steps are the first hosted service, and core migrates before any module.
    builder.Services.AddOrvanoDatabase(builder.Configuration);

    // The event pipeline (spec 0008): the relay, the consumers, the job runner and the scheduler. Running jobs get
    // Jobs:ShutdownGrace on a clean stop, so the host waits that long plus 10 seconds.
    builder.Services.AddOrvanoPipeline(builder.Configuration);
    builder.Services.AddOptions<HostOptions>().Configure<IOptions<JobsOptions>>((host, jobs) => host.ShutdownTimeout = jobs.Value.ShutdownGrace + TimeSpan.FromSeconds(10));

    // Secrets encryption (spec 0009): the master key from Secrets:MasterKey or Secrets:MasterKeyFile, checked at startup.
    builder.Services.AddOrvanoSecrets(builder.Configuration);

    // The audit log (spec 0014): the admin read endpoints and the optional retention trim under Audit:.
    builder.Services.AddOrvanoAudit();

    // The setup check (spec 0091): setup.get_checks for admins; each module adds its own checks.
    builder.Services.AddOrvanoSetupChecks();

    // The update check (spec 0095): update.get_status for admins and a daily read of the release feed, nothing stored.
    builder.Services.AddOrvanoUpdates();

    builder.Services.AddProjectsModule();

    // Console accounts, the instance claim and sessions (spec 0010). After Projects, whose membership directory it reads.
    builder.Services.AddAuthModule(builder.Configuration);

    // SMTP settings, the auth email templates and the queued auth emails (spec 0017). After Projects and Auth, whose
    // directories it reads.
    builder.Services.AddEmailModule();
    builder.Services.AddDatabaseModule();

    // Agent tokens (spec 0033). After Projects and Auth, whose directories it reads.
    builder.Services.AddAiModule();

    // Buckets and files (spec 0041). After Projects, whose directory it reads, and after the Database module.
    builder.Services.AddStorageModule();

    // Webhook endpoints and signed delivery (spec 0057). After Projects, whose directory it reads.
    builder.Services.AddWebhooksModule();

    // The tenant log stream (spec 0065): replaces the API's no op ITenantLog with its buffer and writer.
    builder.Services.AddLogsModule();

    // Per project usage counts (spec 0084): replaces the API's no op IUsageCounter with its buffer and flusher.
    builder.Services.AddUsageModule();
    // Realtime (spec 0042). Last: it reads the credential checks and the schema overview the modules above register.
    builder.Services.AddRealtimeModule();

    builder.Services.AddHealthChecks()
        .AddCheck<DatabaseBootstrapCheck>(DatabaseBootstrapCheck.Name, tags: [ReadinessTag.Ready])
        .AddCheck<PostgresReadinessCheck>(PostgresReadinessCheck.Name, tags: [ReadinessTag.Ready]);

    // The rules every /v1 endpoint follows: errors, JSON, validation, rate limits, safe retries and dry runs (spec 0006).
    builder.Services.AddOrvanoApi(builder.Configuration);
    builder.Services.AddErrors(ConsoleFilesEndpoints.NotBuilt);

    // The executor settings and client (spec 0053).
    builder.Services.AddFunctionsModule();

    // The GitHub App, its webhook and the source fetch (spec 0066). After Functions, whose push target it routes to.
    builder.Services.AddGitHubModule();

    // Static sites and deployments, served on the sites domain by a host branch (spec 0076).
    builder.Services.AddSitesModule();

    // Backups and restores (spec 0092): after every module whose folders, store and schema fingerprints it reads.
    builder.Services.AddBackupsModule(builder.Configuration);
    builder.Services.AddConsoleFilesOptions();

    if (contract.Options is not null)
    {
        ContractCommand.Prepare(builder);
    }

    var app = builder.Build();

    // Spec 0093: the metrics port, when on, answers only on its own socket port, before anything else.
    app.UseOrvanoMetricsPort();

    // The WebSocket upgrade for /v1/realtime (spec 0042): it only adds the upgrade feature and writes no response, so it
    // may come before the pipeline.
    app.UseWebSockets();

    // First to answer, so every response (health and console included) carries Orvano-Request-Id. Nothing may sit between its stages.
    app.UseOrvanoApi();

    app.MapLiveness();
    app.MapHealthChecks("/readyz", new HealthCheckOptions
    {
        Predicate = registration => registration.Tags.Contains(ReadinessTag.Ready),
        ResponseWriter = HealthEndpoints.WriteResponseAsync,
    });
    app.MapConsoleFiles();
    var v1 = app.MapV1();
    v1.MapProjectsEndpoints();
    v1.MapAuthEndpoints(app);
    v1.MapEmailEndpoints();
    v1.MapDatabaseEndpoints();
    v1.MapAiEndpoints(app);
    v1.MapStorageEndpoints();
    v1.MapRealtimeEndpoints();
    v1.MapWebhooksEndpoints();
    v1.MapLogsEndpoints();
    v1.MapUsageEndpoints();
    v1.MapFunctionsEndpoints(app);
    v1.MapGitHubEndpoints(app);
    v1.MapSitesEndpoints(app);
    v1.MapBackupsEndpoints();

    if (contract.Options is { } export)
    {
        return await ContractCommand.RunAsync(app, export);
    }

    if (backupCommand)
    {
        return await Orvano.Modules.Backups.Commands.BackupCommands.RunAsync(app.Services, args, Console.Out, CancellationToken.None);
    }

    running = true;
    await app.RunAsync();
}
#pragma warning disable CA1031 // Every failure out of the host is fatal: only the message and the exit code are left.
catch (Exception exception) when (System.Reflection.Assembly.GetEntryAssembly() == typeof(Program).Assembly)
#pragma warning restore CA1031
{
    // Only in its own process: under WebApplicationFactory the exception is how the factory learns that startup failed.
    // A host that was running has logged the failure itself ("Hosting failed to start").
    return running ? StartupFailure.ExitCode : await StartupFailure.ReportAsync(exception);
}

// A fatal database startup failure sets the exit code to 1 before it stops the host.
return Environment.ExitCode;

/// <summary>The tag that puts a health check into <c>/readyz</c>.</summary>
internal static class ReadinessTag
{
    public const string Ready = "ready";
}
