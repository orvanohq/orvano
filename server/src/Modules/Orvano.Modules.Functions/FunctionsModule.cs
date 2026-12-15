using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Builds;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Executor;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Setup;
using Orvano.Modules.Functions.Builds;
using Orvano.Modules.Functions.CallKeys;
using Orvano.Modules.Functions.Calls;
using Orvano.Modules.Functions.Cleanup;
using Orvano.Modules.Functions.Deployments;
using Orvano.Modules.Functions.Functions;
using Orvano.Modules.Functions.GitHub;
using Orvano.Modules.Functions.Invocations;
using Orvano.Modules.Functions.Persistence;
using Orvano.Modules.Functions.Runs;
using Orvano.Modules.Functions.Runtimes;
using Orvano.Modules.Functions.Secrets;
using Orvano.Modules.Functions.Setup;
using Orvano.Modules.Functions.Triggers;
using Orvano.Wire.Api;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions;

/// <summary>The Functions module's two public entry points (spec 0053, spec 0055).</summary>
public static class FunctionsModule
{
    /// <summary>
    /// Registers the module: the <c>Executor</c> settings and client (spec 0053), and the <c>Functions</c> settings, the
    /// <c>functions</c> schema, the build job, the cleanup jobs and the <c>project.deleted</c> consumer (spec 0055).
    /// </summary>
    public static IServiceCollection AddFunctionsModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSetupCheck<RunnerSetupCheck>();
        services.AddOrvanoExecutorClient();

        services.AddOptions<FunctionsOptions>().BindConfiguration(FunctionsOptions.Section).ValidateOnStart();
        services.AddSingleton<IBackedUpRoot, Backups.FunctionsBackedUpRoot>();
        services.AddSingleton<IValidateOptions<FunctionsOptions>, FunctionsOptionsValidator>();
        services.AddOrvanoDbContext<FunctionsDbContext>(FunctionsDbContext.Schema, functions: [FunctionsDbContext.FindGitHubLinks]);
        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<FunctionsMetrics>();
        services.AddSingleton<SourceFiles>();
        services.AddOrvanoRuntimeImages();
        services.AddSingleton<BuildLogSignals<BuildId>>();
        services.AddSingleton<BuildGate>();
        services.AddScoped<FunctionInvoker>();
        services.AddSingleton<SealedSecretCache>();
        services.AddScoped<IRunSecrets, RunSecrets>();
        services.AddSingleton<Orvano.Contracts.IFunctionStanding, FunctionStanding>();
        services.AddSingleton<FunctionDirectory>();
        services.AddSingleton<Orvano.Contracts.IFunctionDirectory>(provider => provider.GetRequiredService<FunctionDirectory>());

        // Spec 0083, AC-9: an active function domain is answered here, before the Sites module's domains branch.
        services.AddSingleton<DomainCallEndpoint>();
        services.AddApiHostBranch("function_domains",
            context => context.RequestServices.GetRequiredService<DomainCallEndpoint>().Matches(context),
            branch => branch.Run(context => context.RequestServices.GetRequiredService<DomainCallEndpoint>().HandleAsync(context)));

        // Spec 0062, AC-7: the function key, one check shared by its identify stage, /fn and the realtime socket.
        services.AddSingleton<FunctionKeyCheck>();
        services.AddSingleton<Orvano.Contracts.ICredentialCheck, FunctionKeyCredentialCheck>();
        services.AddApiStage(ApiStage.Identify, app => app.UseMiddleware<FunctionKeyIdentifyStage>(), order: 165);

        // Spec 0062: the call path both surfaces share.
        services.AddSingleton<CallBudget>();
        services.AddScoped<FunctionCalls>();
        services.AddScoped<Functions.FunctionDeletion>();
        services.AddScoped<Contracts.IApprovalTarget, Functions.FunctionDeleteApprovalTarget>();
        services.AddHostedService<SourcePathCheck>();
        services.AddEvents(
            FunctionChanged.Created, FunctionChanged.Updated, FunctionDeleted.Definition,
            FunctionBuildChanged.Created, FunctionBuildChanged.Started, FunctionBuildChanged.Succeeded, FunctionBuildChanged.Failed,
            FunctionBuildChanged.Canceled, FunctionBuildChanged.Deleted,
            FunctionDeploymentChanged.Created, FunctionDeploymentChanged.Deleted, FunctionDeploymentActivated.Definition,
            SecretChanged.Created, SecretChanged.Updated, SecretChanged.Deleted,
            FunctionTriggerChanged.Created, FunctionTriggerChanged.Updated, FunctionTriggerChanged.Deleted,
            FunctionGitHubLinkChanged.Created, FunctionGitHubLinkChanged.Updated, FunctionGitHubLinkChanged.Deleted,
            FunctionBuildRebuilt.Definition);
        services.AddErrors([.. FunctionsErrors.All]);
        services.AddEventConsumer<FunctionsProjectsConsumer>();
        services.AddJob<RunBuild, BuildJob>(FunctionsJobs.RunBuild);
        services.AddJob<DeleteImages, DeleteImagesJob>(FunctionsJobs.DeleteImages);
        services.AddJob<FunctionsProjectRef, ForgetProjectJob>(FunctionsJobs.ForgetProject);
        services.AddJob<NoPayload, TrimJob>(FunctionsJobs.Trim);
        services.AddSchedule(FunctionsJobs.Trim.Kind, FunctionsJobs.TrimCron, FunctionsJobs.Trim, NoPayload.Value);
        services.AddJob<NoPayload, TrimRunsJob>(FunctionsJobs.TrimRuns);
        services.AddSchedule(FunctionsJobs.TrimRuns.Kind, FunctionsJobs.TrimRunsCron, FunctionsJobs.TrimRuns, NoPayload.Value);

        // Spec 0064: event and cron triggers.
        services.AddScoped<TriggerCalls>();
        services.AddEventConsumer<FunctionTriggersConsumer>();
        services.AddJob<FireEvent, FireEventJob>(FunctionsJobs.FireEvent);
        services.AddJob<FireCron, FireCronJob>(FunctionsJobs.FireCron);

        // Spec 0066: links, the push target and the push deploy job.
        services.AddScoped<GitBuilds>();
        services.AddScoped<GitHubSourceFetch>();
        services.AddScoped<Orvano.Contracts.IGitHubPushTarget, FunctionPushTarget>();
        services.AddJob<DeployPush, DeployPushJob>(FunctionsJobs.DeployPush);

        // Spec 0092, AC-18: images missing after an instance restore are built again.
        services.AddEventConsumer<FunctionsRestoreConsumer>();
        services.AddJob<NoPayload, RestoreImagesJob>(FunctionsJobs.RestoreImages);
        services.AddJob<RebuildImage, RebuildImageJob>(FunctionsJobs.RebuildImage);
        return services;
    }

    /// <summary>
    /// Maps <c>/v1/functions</c> with its builds and <c>/v1/function_runtimes</c>, all <c>management</c> in the project the
    /// <c>Orvano-Project</c> header (or the agent token) names (spec 0055).
    /// </summary>
    public static RouteGroupBuilder MapFunctionsEndpoints(this RouteGroupBuilder v1, IEndpointRouteBuilder root)
    {
        ArgumentNullException.ThrowIfNull(v1);
        ArgumentNullException.ThrowIfNull(root);
        var settings = ((IEndpointRouteBuilder)v1).ServiceProvider.GetRequiredService<IOptions<FunctionsOptions>>().Value;
        var functions = v1.MapGroup("/functions").WithSurface(ApiSurface.Management).RequiresProject();
        FunctionEndpoints.Map(functions);
        BuildEndpoints.Map(functions, settings.Builds.MaxUploadBytes + BuildEndpoints.MultipartOverhead);
        DeploymentEndpoints.Map(functions, settings.Builds.MaxInlineBytes);
        RuntimeEndpoints.Map(v1.MapGroup("/function_runtimes").WithSurface(ApiSurface.Management).RequiresProject());
        SecretEndpoints.Map(v1.MapGroup("/secrets").WithSurface(ApiSurface.Management).RequiresProject());

        // Spec 0062: runs, the direct call on the client surface, and /fn on the root, outside /v1.
        RunEndpoints.Map(functions);
        TriggerEndpoints.Map(functions);
        GitHubLinkEndpoints.Map(functions);
        InvokeEndpoint.MapTwin(functions, (settings.Calls.MaxBodyBytes * 4 / 3) + (64 * 1024));
        InvokeEndpoint.Map(v1.MapGroup("/functions").WithSurface(ApiSurface.Client).RequiresProject(),
            (settings.Calls.MaxBodyBytes * 4 / 3) + (64 * 1024));
        FnEndpoint.Map(root);
        return v1;
    }
}
