using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Setup;
using Orvano.Modules.Projects.ApiKeys;
using Orvano.Modules.Projects.ApiKeys.Forwarding;
using Orvano.Modules.Projects.ApiKeys.Identify;
using Orvano.Modules.Projects.Cors;
using Orvano.Modules.Projects.Members;
using Orvano.Modules.Projects.Persistence;
using Orvano.Modules.Projects.Platforms;
using Orvano.Modules.Projects.Projects;
using Orvano.Modules.Projects.Provisioning;
using Orvano.Modules.Projects.Resolution;
using Orvano.Modules.Projects.Setup;
using Orvano.Wire.Api;
using Orvano.Wire.Events;

namespace Orvano.Modules.Projects;

/// <summary>The Projects module's two public entry points.</summary>
public static class ProjectsModule
{
    /// <summary>
    /// Registers the module: its DbContext on the <c>projects</c> schema, the project provisioner, its events
    /// (<c>project.created</c>, <c>organization.created</c>, <c>member.added</c>, <c>member.role_changed</c>,
    /// <c>member.removed</c>) and errors, the membership and organization
    /// directories, the first run setup (the <c>projects_setup</c> consumer of <c>instance.claimed</c> and the
    /// <c>projects.setup_organization</c> job), joining (the <c>projects_members</c> consumer and the
    /// <c>projects.add_member</c> job), and the startup task that repairs every project's schema and roles and queues
    /// the setup and member jobs again when they never finished. Spec 0012 adds the project and platform endpoints'
    /// services, <c>IProjectDirectory</c>, the two Projects stages (order 200 in <c>Identify</c> and <c>Authorize</c>),
    /// and CORS for <c>client</c> endpoints (stage 5a, the policy provider and the origin copy with its refresh). Spec 0013
    /// adds the key events and errors, and the key stage at order 150 in <c>Identify</c>, between Auth's and the project stage. Call it
    /// after <c>AddOrvanoDatabase</c> and <c>AddOrvanoPipeline</c>.
    /// </summary>
    public static IServiceCollection AddProjectsModule(this IServiceCollection services)
    {
        services.AddOptions<ProjectsOptions>().BindConfiguration(ProjectsOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ProjectsOptions>, ProjectsOptionsValidator>();
        services.AddSetupCheck<AdminSetupCheck>();
        services.AddOrvanoDbContext<ProjectsDbContext>(
            ProjectsDbContext.Schema,
            functions: [ProjectsDbContext.ListWebOrigins, ProjectsDbContext.ListAppSchemes, ProjectsDbContext.FindApiKey],
            startupTask: async (provider, cancellationToken) =>
            {
                await provider.GetRequiredService<ProjectProvisioner>().RepairAllAsync(cancellationToken).ConfigureAwait(false);
                await provider.GetRequiredService<SetupRepair>().RunAsync(cancellationToken).ConfigureAwait(false);
            });
        services.AddScoped<ProjectProvisioner>();
        services.AddScoped<IProjectRoles, ProjectRoles>();
        services.AddScoped<SetupRepair>();
        services.AddSingleton<IMembershipDirectory, MembershipDirectory>();
        services.AddSingleton<IActorStanding, Standing.ActorStanding>();
        services.AddSingleton<IOrganizationDirectory, OrganizationDirectory>();
        services.AddSingleton<IProjectDirectory, ProjectDirectory>();
        services.AddSingleton<ProjectsMetrics>();
        services.AddSingleton<WebOriginSnapshot>();
        services.AddHostedService<WebOriginRefreshService>();
        services.AddCors();
        services.Replace(ServiceDescriptor.Transient<ICorsPolicyProvider, PlatformCorsPolicyProvider>());
        services.AddApiStage(ApiStage.Cors, app =>
        {
            app.UseMiddleware<CorsStage>();
            app.UseCors();
        });
        services.AddEvents(ProjectCreated.Definition, OrganizationCreated.Definition, MemberAdded.Definition, MemberRoleChanged.Definition, MemberRemoved.Definition,
            ProjectRenamed.Definition, ProjectDeleted.Definition, PlatformCreated.Definition, PlatformUpdated.Definition, PlatformDeleted.Definition,
            ApiKeyCreated.Definition, ApiKeyRenamed.Definition, ApiKeyRevoked.Definition, ApiKeyRolled.Definition);
        services.AddSingleton<ApiKeyLookup>();
        services.AddSingleton<ApiKeyTouch>();
        services.AddApiStage(ApiStage.Identify, app => app.UseMiddleware<ClientIpForwardingStage>(), order: 50);
        services.AddApiStage(ApiStage.Authorize, app => app.UseMiddleware<ForwardingRefusalStage>(), order: 50);
        services.AddApiStage(ApiStage.Identify, app => app.UseMiddleware<ApiKeyIdentifyStage>(), order: 150);

        // Spec 0042: the stage's checks, shared with the realtime socket through ICredentialCheck.
        services.AddSingleton<ApiKeyCheck>();
        services.AddSingleton<Orvano.Contracts.ICredentialCheck, ApiKeyCredentialCheck>();
        services.AddApiStage(ApiStage.Identify, app => app.UseMiddleware<ProjectIdentifyStage>(), order: 200);
        services.AddApiStage(ApiStage.Authorize, app => app.UseMiddleware<ProjectAuthorizeStage>(), order: 200);
        services.AddErrors([.. ProjectsErrors.All]);
        services.AddEventConsumer<ProjectsSetupConsumer>();
        services.AddEventConsumer<ProjectsMembersConsumer>();
        services.AddJob<InstanceClaimed, SetupOrganizationJob>(SetupJobs.SetupOrganization);
        services.AddJob<AddMemberPayload, AddMemberJob>(MemberJobs.AddMember);
        return services;
    }

    /// <summary>
    /// Maps <c>/v1/members</c> (spec 0011), <c>/v1/projects</c> and <c>/v1/platforms</c> (spec 0012) and
    /// <c>/v1/api_keys</c> (spec 0013) into the <c>/v1</c> group, tagged <c>management</c>: console, CLI and MCP only, in
    /// no SDK. Every platform and key endpoint acts in the project the <c>Orvano-Project</c> header names. Also maps
    /// <c>GET /v1/api_key</c>, tagged <c>server</c>: the calling key itself.
    /// </summary>
    public static IEndpointRouteBuilder MapProjectsEndpoints(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        var members = v1.MapGroup("/members").WithSurface(ApiSurface.Management);
        ListMembersEndpoint.Map(members);
        ManageMembersEndpoints.Map(members);
        ProjectEndpoints.Map(v1.MapGroup("/projects").WithSurface(ApiSurface.Management));
        PlatformEndpoints.Map(v1.MapGroup("/platforms").WithSurface(ApiSurface.Management).RequiresProject());
        ApiKeyEndpoints.Map(v1.MapGroup("/api_keys").WithSurface(ApiSurface.Management).RequiresProject());
        CurrentApiKeyEndpoint.Map(v1);
        return v1;
    }
}
