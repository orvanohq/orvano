using System.Data.Common;
using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Reads projects for other modules (spec 0012). Implemented by the Projects module on the app login. A module that
/// does work for one project calls <see cref="HoldAsync"/> first, so the project cannot be deleted under it.
/// </summary>
public interface IProjectDirectory
{
    /// <summary>The project, or <see langword="null"/> when no project has this ID.</summary>
    /// <param name="projectId">The project.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<ProjectSummary?> FindAsync(ProjectId projectId, CancellationToken cancellationToken);

    /// <summary>Every project of the instance, oldest first.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyList<ProjectSummary>> ListAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Takes a shared lock on the project's row in the caller's transaction and answers whether the project exists.
    /// While the transaction is open, the project cannot be deleted. Run it as the app login, before any <c>SET ROLE</c>
    /// to a project role, and before touching the project's rows.
    /// </summary>
    /// <param name="connection">The caller's open connection.</param>
    /// <param name="transaction">The caller's open transaction.</param>
    /// <param name="projectId">The project.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<bool> HoldAsync(DbConnection connection, DbTransaction transaction, ProjectId projectId, CancellationToken cancellationToken);

    /// <summary>
    /// Whether <paramref name="origin"/> (<c>scheme://host[:port]</c>) matches one of the project's <c>web</c> platforms
    /// by spec 0012's rule: the exact origin, the host compared in its punycode form, and any port on a loopback host
    /// whose platform names none. Answered from this process's copy of the origins, so a platform added on another
    /// instance is seen within <c>Projects:OriginsRefreshInterval</c> (spec 0018, "Origin check").
    /// </summary>
    /// <param name="projectId">The project.</param>
    /// <param name="origin">The origin to check.</param>
    bool IsRegisteredWebOrigin(ProjectId projectId, string origin);

    /// <summary>
    /// Whether <paramref name="scheme"/>, compared lowercase, is the identifier of one of the project's <c>ios</c> or
    /// <c>android</c> platforms (spec 0025), so an OAuth start may send the person back to the app through it. Answered
    /// from the same copy as <see cref="IsRegisteredWebOrigin"/>; an identifier that is not a URI scheme never matches.
    /// </summary>
    /// <param name="projectId">The project.</param>
    /// <param name="scheme">The URI scheme of a redirect, such as <c>com.example.app</c>.</param>
    bool IsRegisteredAppScheme(ProjectId projectId, string scheme);
}

/// <summary>A project, as other modules see it.</summary>
/// <param name="Id">The project.</param>
/// <param name="OrganizationId">The organization it belongs to.</param>
/// <param name="Name">Its name.</param>
/// <param name="CreatedAt">When it was created; also its <c>default</c> database's creation time (spec 0094).</param>
public sealed record ProjectSummary(ProjectId Id, OrganizationId OrganizationId, string Name, DateTimeOffset CreatedAt = default);
