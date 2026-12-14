using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>Counts a project's failing custom domains for its health (spec 0084, AC-5, AC-8). Answered by the Sites module.</summary>
public interface IFailingDomains
{
    /// <summary>Verified domains whose recheck is failing. 0 for a project with none.</summary>
    Task<int> CountAsync(ProjectId projectId, CancellationToken cancellationToken);
}
