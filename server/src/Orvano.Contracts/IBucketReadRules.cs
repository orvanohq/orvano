using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Who may read each bucket's files, for other modules (spec 0042: the realtime <c>storage.{bucket}</c> channel).
/// Implemented by the Storage module from the same decision its file endpoints use, read under the project wall; it
/// checks no caller.
/// </summary>
public interface IBucketReadRules
{
    /// <summary>Every bucket of the project with its effective read rule.</summary>
    /// <param name="projectId">The project.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyList<BucketReadRule>> GetAsync(ProjectId projectId, CancellationToken cancellationToken);
}

/// <summary>One bucket's effective read rule.</summary>
/// <param name="BucketId">The bucket.</param>
/// <param name="Name">Its name, which <c>storage.file.*</c> events carry as their resource.</param>
/// <param name="Read">Who may read its files under rules, as principal strings (spec 0030); empty allows only callers
/// that bypass rules (server keys, agents with <c>admin</c>).</param>
public sealed record BucketReadRule(BucketId BucketId, string Name, IReadOnlyList<string> Read);
