using Microsoft.AspNetCore.Builder;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Api.Access;

/// <summary>
/// Marks an endpoint that acts in one project, named by the <c>Orvano-Project</c> header (spec 0012). The Projects
/// module resolves the header in <c>Identify</c> and refuses a missing, malformed or unknown project in <c>Authorize</c>.
/// An endpoint without the mark never reads the header.
/// </summary>
public sealed class RequiresProjectMetadata
{
    /// <summary>The one instance.</summary>
    public static readonly RequiresProjectMetadata Instance = new();

    private RequiresProjectMetadata()
    {
    }
}

/// <summary>The project mark of spec 0012.</summary>
public static class ProjectConventions
{
    /// <summary>
    /// The endpoint acts in the project the <c>Orvano-Project</c> header names: <c>ITenantContext.ProjectId</c> is set
    /// before the handler runs, and the contract lists the header as required.
    /// </summary>
    public static TBuilder RequiresProject<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(RequiresProjectMetadata.Instance);
    }
}

/// <summary>
/// The project the Projects module resolved from <c>Orvano-Project</c> for an anonymous endpoint marked
/// <c>RequiresProject</c> (spec 0016), left on <c>HttpContext.Features</c> with no caller set. The session refresh reads
/// it, then sets the caller itself once the token is found.
/// </summary>
/// <param name="ProjectId">The project, which exists.</param>
/// <param name="OrganizationId">Its organization.</param>
public sealed record AnonymousProject(ProjectId ProjectId, OrganizationId OrganizationId);

/// <summary>
/// The project errors other modules declare (spec 0012). They live here so a module beside Projects can name them on its
/// own endpoints; the Projects module registers them.
/// </summary>
public static class ProjectErrors
{
    private const string Docs = "/docs/start/projects-and-platforms/";

    /// <summary><c>project.not_found</c>: no project of the caller's organization has the ID.</summary>
    public static readonly ErrorDefinition ProjectNotFound = new("project.not_found", 404, "Project not found",
        "No project of your organization has this ID. It may have been deleted.",
        "List the projects to find the right ID.",
        Docs);

    /// <summary><c>project.required</c>: the call acts in a project and the request named none.</summary>
    public static readonly ErrorDefinition ProjectRequired = new("project.required", 400, "This call needs a project",
        "The call acts in one project, and the request named none.",
        "Send the project's ID in the `Orvano-Project` header.",
        Docs);
}
