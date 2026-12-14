using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Finds a project's functions by name and names them by ID (spec 0083, AC-2): how the Sites module attaches a custom domain
/// to a function and answers its name, without naming the Functions module's tables. Implemented by the Functions module.
/// </summary>
public interface IFunctionDirectory
{
    /// <summary>The ID of the function named <paramref name="name"/> in <paramref name="project"/>, or null. A read that fails throws.</summary>
    /// <param name="project">The project.</param>
    /// <param name="name">The function's name, as the caller sent it; a malformed name simply misses.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<FunctionId?> FindAsync(ProjectId project, string name, CancellationToken cancellationToken);

    /// <summary>The names of those of <paramref name="ids"/> that still exist in <paramref name="project"/>; a missing one is left out.</summary>
    /// <param name="project">The project.</param>
    /// <param name="ids">The function IDs to name.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyDictionary<FunctionId, string>> NamesAsync(ProjectId project, IReadOnlyCollection<FunctionId> ids, CancellationToken cancellationToken);
}
