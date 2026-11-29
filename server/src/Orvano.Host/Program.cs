// The orvano host. It wires every module into one process.
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Orvano.Host.ConsoleFiles;
using Orvano.Host.Executor;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Errors;
using Orvano.Modules.Projects;

// The container health probe runs before any host is built (spec 0002, "The healthcheck argument").
if (HealthProbe.IsRequested(args))
{
    return await HealthProbe.RunAsync();
}

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

// The database comes first: its startup steps are the first hosted service, and core migrates before any module.
builder.Services.AddOrvanoDatabase(builder.Configuration);
builder.Services.AddProjectsModule();

builder.Services.AddHealthChecks()
    .AddCheck<DatabaseBootstrapCheck>(DatabaseBootstrapCheck.Name, tags: [ReadinessTag.Ready])
    .AddCheck<PostgresReadinessCheck>(PostgresReadinessCheck.Name, tags: [ReadinessTag.Ready]);

// Binding failures throw in every environment, so OrvanoExceptionHandler can answer them as problem+json (spec 0005).
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<OrvanoExceptionHandler>();
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

builder.Services.AddExecutorOptions();
builder.Services.AddConsoleFilesOptions();

var app = builder.Build();

app.UseExceptionHandler();

app.MapLiveness();
app.MapHealthChecks("/readyz", new HealthCheckOptions
{
    Predicate = registration => registration.Tags.Contains(ReadinessTag.Ready),
    ResponseWriter = HealthEndpoints.WriteResponseAsync,
});
app.MapConsoleFiles();
app.MapProjectsEndpoints();

await app.RunAsync();

// A fatal database startup failure sets the exit code to 1 before it stops the host.
return Environment.ExitCode;

/// <summary>The tag that puts a health check into <c>/readyz</c>.</summary>
internal static class ReadinessTag
{
    public const string Ready = "ready";
}
