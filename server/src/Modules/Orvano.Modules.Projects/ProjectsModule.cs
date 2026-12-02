using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Projects.Members;
using Orvano.Modules.Projects.Persistence;
using Orvano.Modules.Projects.Provisioning;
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
    /// the setup and member jobs again when they never finished. Call it after <c>AddOrvanoDatabase</c> and
    /// <c>AddOrvanoPipeline</c>.
    /// </summary>
    public static IServiceCollection AddProjectsModule(this IServiceCollection services)
    {
        services.AddOrvanoDbContext<ProjectsDbContext>(
            ProjectsDbContext.Schema,
            startupTask: async (provider, cancellationToken) =>
            {
                await provider.GetRequiredService<ProjectProvisioner>().RepairAllAsync(cancellationToken).ConfigureAwait(false);
                await provider.GetRequiredService<SetupRepair>().RunAsync(cancellationToken).ConfigureAwait(false);
            });
        services.AddScoped<ProjectProvisioner>();
        services.AddScoped<SetupRepair>();
        services.AddSingleton<IMembershipDirectory, MembershipDirectory>();
        services.AddSingleton<IOrganizationDirectory, OrganizationDirectory>();
        services.AddEvents(ProjectCreated.Definition, OrganizationCreated.Definition, MemberAdded.Definition, MemberRoleChanged.Definition, MemberRemoved.Definition);
        services.AddErrors([.. ProjectsErrors.All]);
        services.AddEventConsumer<ProjectsSetupConsumer>();
        services.AddEventConsumer<ProjectsMembersConsumer>();
        services.AddJob<InstanceClaimed, SetupOrganizationJob>(SetupJobs.SetupOrganization);
        services.AddJob<AddMemberPayload, AddMemberJob>(MemberJobs.AddMember);
        return services;
    }

    /// <summary>
    /// Maps <c>/v1/members</c> into the <c>/v1</c> group (spec 0011), tagged <c>management</c>: console only, in no SDK.
    /// Feature 14 adds the project endpoints over the provisioner.
    /// </summary>
    public static IEndpointRouteBuilder MapProjectsEndpoints(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        var members = v1.MapGroup("/members").WithSurface(ApiSurface.Management);
        ListMembersEndpoint.Map(members);
        ManageMembersEndpoints.Map(members);
        return v1;
    }
}
