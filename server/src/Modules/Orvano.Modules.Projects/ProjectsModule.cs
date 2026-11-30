using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Projects.Persistence;
using Orvano.Modules.Projects.Provisioning;
using Orvano.Wire.Events;

namespace Orvano.Modules.Projects;

/// <summary>The Projects module's two public entry points.</summary>
public static class ProjectsModule
{
    /// <summary>
    /// Registers the module: its DbContext on the <c>projects</c> schema, the project provisioner, its event
    /// (<c>project.created</c>), and the startup task that repairs every project's schema and roles. Call it after
    /// <c>AddOrvanoDatabase</c>.
    /// </summary>
    public static IServiceCollection AddProjectsModule(this IServiceCollection services)
    {
        services.AddOrvanoDbContext<ProjectsDbContext>(
            ProjectsDbContext.Schema,
            startupTask: (provider, cancellationToken) => provider.GetRequiredService<ProjectProvisioner>().RepairAllAsync(cancellationToken));
        services.AddScoped<ProjectProvisioner>();
        services.AddEvents(ProjectCreated.Definition);
        return services;
    }

    /// <summary>Maps the module's endpoints. None yet: feature 14 adds the project endpoints over the provisioner.</summary>
    public static IEndpointRouteBuilder MapProjectsEndpoints(this IEndpointRouteBuilder endpoints) => endpoints;
}
