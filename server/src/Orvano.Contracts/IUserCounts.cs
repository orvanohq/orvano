using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>A project's end user counts (spec 0084, AC-5).</summary>
/// <param name="Total">Every user of the project.</param>
/// <param name="Active24h">Users whose last sign in is in the last 24 hours.</param>
/// <param name="Active7d">Users whose last sign in is in the last 7 days.</param>
public sealed record UserCounts(long Total, long Active24h, long Active7d);

/// <summary>Counts a project's end users for its usage figures (spec 0084, AC-5). Answered by the Auth module.</summary>
public interface IUserCounts
{
    /// <summary>
    /// Counts the project's users: all, and those who signed in at or after <paramref name="since24h"/> and
    /// <paramref name="since7d"/>. Zeros for a project with none.
    /// </summary>
    Task<UserCounts> CountAsync(ProjectId projectId, DateTimeOffset since24h, DateTimeOffset since7d, CancellationToken cancellationToken);
}
