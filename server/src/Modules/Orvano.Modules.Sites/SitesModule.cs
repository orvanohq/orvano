using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Builds;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Executor;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Setup;
using Orvano.Modules.Sites.Builds;
using Orvano.Modules.Sites.Cleanup;
using Orvano.Modules.Sites.Deployments;
using Orvano.Modules.Sites.Domains;
using Orvano.Modules.Sites.Files;
using Orvano.Modules.Sites.GitHub;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Modules.Sites.Setup;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Api;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites;

/// <summary>
/// The Sites module (spec 0076): static sites and their immutable deployments, served on <c>*.&lt;sites host&gt;</c> by a
/// host branch outside the <c>/v1</c> pipeline.
/// </summary>
public static class SitesModule
{
    /// <summary>Registers the module's options, schema, stores, serving, jobs, errors and events.</summary>
    public static IServiceCollection AddSitesModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<SitesOptions>().BindConfiguration(SitesOptions.Section).ValidateOnStart();
        services.AddSingleton<Orvano.Contracts.IBackedUpRoot, Backups.SitesBackedUpRoot>();
        services.AddSingleton<IValidateOptions<SitesOptions>, SitesOptionsValidator>();
        services.AddOrvanoDbContext<SitesDbContext>(SitesDbContext.Schema, functions:
            [SitesDbContext.FindRoute, SitesDbContext.DomainRoutes, SitesDbContext.DueDomains, SitesDbContext.HolderOf, SitesDbContext.MakeDue,
            SitesDbContext.FindGitHubLinks, SitesDbContext.PrunableSites]);
        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<SitesMetrics>();
        services.AddSingleton<SiteAddresses>();
        services.AddSingleton<SiteFiles>();
        services.AddHostedService<SiteRootCheck>();
        services.AddSingleton<SiteFileLock>();
        services.AddSingleton<UploadGate>();
        services.AddSingleton<RouteCache>();
        services.AddSingleton<ManifestCache>();
        services.AddSingleton<SsrAddressGate>();
        services.AddSingleton<SiteNoticeGate>();
        services.AddSingleton<SiteLogPump>();
        services.AddHostedService<SiteLogPumpHost>();
        services.AddScoped<SsrForwarder>();
        services.AddSingleton<SiteServer>();
        services.TryAddSingleton<IProbeTransport, HttpProbeTransport>();
        services.TryAddScoped<InstanceProbe>();
        services.AddSetupCheck<HostSetupChecks>();
        services.AddApiHostBranch("sites",
            context => context.RequestServices.GetRequiredService<SiteServer>().TryResolve(context) is not null,
            branch => branch.Run(context => context.RequestServices.GetRequiredService<SiteServer>().ServeAsync(context)));

        // Spec 0083: custom domains. The Functions module's function_domains branch answers an active function domain.
        services.AddSingleton<DomainRouting>();

        // Spec 0101, AC-3: no request to an address a tenant chose comes back in through a site. The second name finds a
        // wildcard record that points somewhere the first does not.
        services.AddOptions<Orvano.Infrastructure.Outbound.OutboundOptions>().Configure<IOptions<SitesOptions>>((outbound, sites) =>
        {
            if (SitesBase.TryParse(sites.Value.BaseUrl, out var parsed, out _))
            {
                outbound.AddOwnHost(parsed.Host);
                outbound.AddOwnHost("orvano-own-address." + parsed.Host);
            }

            if (DomainRouting.TryParseAddresses(sites.Value.Domains.RoutingAddresses, out var addresses, out _))
            {
                foreach (var address in addresses)
                {
                    outbound.AddOwnAddress(address);
                }
            }
        });
        services.AddSingleton<DomainRoutes>();
        services.AddSingleton<Orvano.Contracts.ICustomDomainRoutes>(provider => provider.GetRequiredService<DomainRoutes>());
        services.AddHostedService<DomainRoutesRefresh>();
        services.AddHostedService<DomainStartupWarning>();
        services.TryAddSingleton<IDomainDns, DomainDns>();
        services.AddSingleton<VerifyRate>();
        services.AddSingleton<Contracts.IFailingDomains, Domains.FailingDomainsReader>();
        services.AddScoped<DomainChecks>();
        services.AddScoped<DomainDetach>();
        services.AddScoped<Sites.SiteDeletion>();
        services.AddScoped<Contracts.IApprovalTarget, Sites.SiteDeleteApprovalTarget>();
        services.AddSingleton<DomainServer>();
        services.AddApiHostBranch("domains",
            context => context.RequestServices.GetRequiredService<DomainServer>().Matches(context),
            branch => branch.Run(context => context.RequestServices.GetRequiredService<DomainServer>().ServeAsync(context)));
        services.AddEventConsumer<SitesFunctionsConsumer>();
        services.AddJob<NoPayload, DomainCheckJob>(DomainJobs.Check);
        services.AddSchedule(DomainJobs.Check.Kind, DomainJobs.CheckCron, DomainJobs.Check, NoPayload.Value);
        services.AddJob<DomainRelease, DomainReleaseJob>(DomainJobs.Release);
        services.AddJob<DetachFunction, DetachFunctionJob>(DomainJobs.DetachFunction);
        services.AddOrvanoExecutorClient();
        services.AddOrvanoRuntimeImages();
        services.AddSingleton<BuildLogSignals<SiteDeploymentId>>();
        services.AddSingleton<SiteBuildGate>();
        services.AddEventConsumer<SitesProjectsConsumer>();
        services.AddJob<SitesProjectRef, ForgetProjectJob>(SitesJobs.ForgetProject);
        services.AddJob<DeleteSiteFiles, DeleteFilesJob>(SitesJobs.DeleteFiles);
        services.AddJob<NoPayload, SweepJob>(SitesJobs.Sweep);

        // Spec 0092, AC-18: Next.js images missing after an instance restore are built again.
        services.AddEventConsumer<SitesRestoreConsumer>();
        services.AddJob<NoPayload, RestoreSiteImagesJob>(SitesJobs.RestoreImages);
        services.AddJob<RebuildSiteImage, RebuildSiteImageJob>(SitesJobs.RebuildImage);
        services.AddJob<RunSiteBuild, SiteBuildJob>(SitesJobs.RunBuild);
        services.AddJob<DeleteSiteImages, DeleteSiteImagesJob>(SitesJobs.DeleteImages);
        services.AddSchedule(SitesJobs.Sweep.Kind, SitesJobs.SweepCron, SitesJobs.Sweep, NoPayload.Value);

        // Spec 0087: GitHub deploys, aliases and pull request comments.
        services.AddScoped<PreviewAliases>();
        services.AddScoped<Contracts.IGitHubPushTarget, SitePushTarget>();
        services.AddScoped<Contracts.IGitHubRefTarget, SiteRefTarget>();
        services.AddJob<DeploySitePush, DeployPushJob>(SitesJobs.DeployPush);
        services.AddJob<SitePullRequestEvent, PullRequestJob>(SitesJobs.PullRequest);
        services.AddJob<SiteBranchDeleted, BranchDeletedJob>(SitesJobs.BranchDeleted);
        services.AddJob<SitePrComment, PullRequestCommentJob>(SitesJobs.PrComment);
        services.AddJob<NoPayload, PrunePreviewsJob>(SitesJobs.PrunePreviews);
        services.AddSchedule(SitesJobs.PrunePreviews.Kind, SitesJobs.PruneCron, SitesJobs.PrunePreviews, NoPayload.Value);
        services.AddErrors([.. SitesErrors.All]);
        services.AddEvents(SiteChanged.Created, SiteChanged.Updated, SiteDeleted.Definition, SitePointersMoved.Promoted, SitePointersMoved.RolledBack,
            SiteDeploymentCreated.Definition, SiteDeploymentBuildChanged.BuildStarted, SiteDeploymentBuildChanged.Ready, SiteDeploymentBuildChanged.BuildFailed,
            SiteDeploymentBuildChanged.Expired, DomainChanged.Created, DomainChanged.Updated, DomainChanged.Verified, DomainChanged.Unverified,
            DomainChanged.Deleted, SiteGitHubLinkChanged.Created, SiteGitHubLinkChanged.Updated, SiteGitHubLinkChanged.Deleted, SiteAliasChanged.Created,
            SiteAliasChanged.Updated, SiteAliasChanged.Deleted, SiteDeploymentDeleted.Definition, SiteDeploymentRebuilt.Definition);
        return services;
    }

    /// <summary>Maps <c>/v1/sites</c>, <c>/v1/domains</c> and, on the root, the TLS ask endpoint <c>/sites/tls/ask</c>.</summary>
    public static RouteGroupBuilder MapSitesEndpoints(this RouteGroupBuilder v1, IEndpointRouteBuilder root)
    {
        ArgumentNullException.ThrowIfNull(v1);
        ArgumentNullException.ThrowIfNull(root);
        var uploads = ((IEndpointRouteBuilder)v1).ServiceProvider.GetRequiredService<IOptions<SitesOptions>>().Value.Uploads;
        var sites = v1.MapGroup("/sites").WithSurface(ApiSurface.Management).RequiresProject();
        SiteEndpoints.Map(sites);
        DeploymentEndpoints.Map(sites, uploads.MaxUploadBytes + DeploymentEndpoints.MultipartOverhead, uploads.MaxInlineBytes);
        SiteGitHubLinkEndpoints.Map(sites);
        DomainEndpoints.Map(v1.MapGroup("/domains").WithSurface(ApiSurface.Management).RequiresProject());
        TlsAskEndpoint.Map(root);
        SetupProbeEndpoint.Map(root);
        return v1;
    }
}
