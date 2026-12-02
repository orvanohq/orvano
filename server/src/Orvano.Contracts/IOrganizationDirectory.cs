using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Reads the instance's one organization (spec 0011). Implemented by the Projects module, which owns organizations; the
/// Auth module reads it for the invite page and to put the organization on the rows its jobs write.
/// </summary>
public interface IOrganizationDirectory
{
    /// <summary>The organization, or <see langword="null"/> before first run setup has made it.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<OrganizationSummary?> GetAsync(CancellationToken cancellationToken);
}

/// <summary>An organization.</summary>
/// <param name="Id">The organization.</param>
/// <param name="Name">Its name.</param>
/// <param name="Slug">Its slug.</param>
public sealed record OrganizationSummary(OrganizationId Id, string Name, string Slug);
