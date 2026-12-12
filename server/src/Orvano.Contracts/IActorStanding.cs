using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Whether a caller may still do what it did earlier (spec 0056): a scheduled send checks its creator when it is due.
/// Implemented by the Projects module, which owns keys and members. Reads on its own connection.
/// </summary>
public interface IActorStanding
{
    /// <summary>
    /// For an <see cref="ActorType.ApiKey"/>: the key exists in <paramref name="project"/>, is not revoked and holds
    /// <paramref name="scope"/> (expiry is ignored). For an <see cref="ActorType.Account"/>: the account is a member of
    /// the project's organization with <paramref name="minimumRole"/> or higher. For an <see cref="ActorType.Function"/>
    /// (spec 0062): the function still exists in the project, through <see cref="IFunctionStanding"/>. Any other actor: false. A read that
    /// fails throws; it is never taken as an answer.
    /// </summary>
    /// <param name="project">The project the earlier action was made in.</param>
    /// <param name="type">The actor's type.</param>
    /// <param name="id">The key's or the account's ID.</param>
    /// <param name="scope">The scope a key must still hold, such as <c>email.write</c>.</param>
    /// <param name="minimumRole">The lowest role a member must still hold: <c>viewer</c>, <c>developer</c> or <c>admin</c>.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<bool> StillMayAsync(ProjectId project, ActorType type, Guid id, string scope, string minimumRole, CancellationToken cancellationToken);
}
