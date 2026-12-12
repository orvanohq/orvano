using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Whether a function still exists (spec 0062, AC-7): the standing of a <c>function</c> actor, which acted with the key
/// of one of its calls. Implemented by the Functions module; Projects' <see cref="IActorStanding"/> asks it.
/// </summary>
public interface IFunctionStanding
{
    /// <summary>Whether <paramref name="functionId"/> exists in <paramref name="project"/>. A read that fails throws.</summary>
    /// <param name="project">The project the function acted in.</param>
    /// <param name="functionId">The function's ID.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<bool> ExistsAsync(ProjectId project, FunctionId functionId, CancellationToken cancellationToken);
}
