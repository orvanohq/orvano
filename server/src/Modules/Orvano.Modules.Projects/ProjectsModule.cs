using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Contracts;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Projects.Members;
using Orvano.Modules.Projects.Persistence;
using Orvano.Modules.Projects.Provisioning;
using Orvano.Modules.Projects.Setup;
using Orvano.Wire.Events;

namespace Orvano.Modules.Projects;

/// <summary>The Projects module's two public entry points.</summary>
public static class ProjectsModule
{
    /// <summary>
    /// Registers the module: its DbContext on the <c>projects</c> schema, the project provisioner, its events
    /// (<c>project.created</c>, <c>organization.created</c>, <c>member.added</c>), the membership directory, the first
    /// run setup (the <c>projects_setup</c> consumer of <c>instance.claimed</c> and the
    /// <c>projects.setup_organization</c> job), and the startup task that repairs every project's schema and roles and
    /// queues the setup job again when it never finished. Call it after <c>AddOrvanoDatabase</c> and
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
        services.AddEvents(ProjectCreated.Definition, OrganizationCreated.Definition, MemberAdded.Definition);
        services.AddEventConsumer<ProjectsSetupConsumer>();
        services.AddJob<InstanceClaimed, SetupOrganizationJob>(SetupJobs.SetupOrganization);
        return services;
    }

    /// <summary>Maps the module's endpoints. None yet: feature 14 adds the project endpoints over the provisioner.</summary>
    public static IEndpointRouteBuilder MapProjectsEndpoints(this IEndpointRouteBuilder endpoints) => endpoints;
}
