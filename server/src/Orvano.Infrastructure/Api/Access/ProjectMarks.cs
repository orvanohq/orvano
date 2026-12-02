using Microsoft.AspNetCore.Builder;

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
