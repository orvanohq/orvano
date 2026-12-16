using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// The project roles an instance restore needs (spec 0092, AC-15 steps 3 and 5), implemented by the Projects module with
/// the same code that makes and repairs them for a project.
/// </summary>
public interface IProjectRoles
{
    /// <summary>Makes each project's <c>owner</c>, <c>api</c> and <c>sql</c> roles when missing, before a dump that names them is restored.</summary>
    /// <param name="projects">The projects the backup holds.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    Task EnsureRolesAsync(IReadOnlyList<ProjectId> projects, CancellationToken cancellationToken);

    /// <summary>Repairs every project's roles, grants, schema owner and SQL login, as startup does.</summary>
    /// <param name="cancellationToken">Cancels the work.</param>
    Task RepairAllAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The databases an instance restore repairs after the dump (spec 0094, AC-20), implemented by the Database module with
/// the same code its startup repair runs; ordered after <see cref="IProjectRoles.RepairAllAsync"/>.
/// </summary>
public interface IDatabaseRepair
{
    /// <summary>Repairs every stored database's schema, grants, table owner, SQL login and console policy, as startup does.</summary>
    /// <param name="cancellationToken">Cancels the work.</param>
    Task RepairAllAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The file store check (spec 0047), run by an instance restore against the restored database (spec 0092, AC-15 step 7).
/// Implemented by the Storage module.
/// </summary>
public interface IStoreCheck
{
    /// <summary>The store check's message when the store does not match the database, or <see langword="null"/> when it does.</summary>
    /// <param name="cancellationToken">Cancels the check.</param>
    Task<string?> CheckAsync(CancellationToken cancellationToken);
}
