using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>Counts a project's failing webhook endpoints for its health (spec 0084, AC-5, AC-8). Answered by the Webhooks module.</summary>
public interface IFailingWebhooks
{
    /// <summary>Endpoints that are on and failing, or that turned themselves off for failing. 0 for a project with none.</summary>
    Task<int> CountAsync(ProjectId projectId, CancellationToken cancellationToken);
}
