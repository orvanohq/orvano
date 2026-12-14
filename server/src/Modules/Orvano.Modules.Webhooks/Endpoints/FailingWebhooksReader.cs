using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Webhooks.Endpoints;

/// <summary>
/// <see cref="IFailingWebhooks"/> (spec 0084, AC-5): the project's endpoints that are failing now (on, with
/// <c>failing_since</c> set) or were turned off for failing, under its wall.
/// </summary>
internal sealed class FailingWebhooksReader(NpgsqlDataSource database) : IFailingWebhooks
{
    private const string Count =
        """
        SELECT count(*)::integer FROM webhooks.endpoints
        WHERE project_id = $1 AND ((enabled AND failing_since IS NOT NULL) OR (NOT enabled AND disabled_reason = 'failing'))
        """;

    public Task<int> CountAsync(ProjectId projectId, CancellationToken cancellationToken) =>
        WalledRead.SingleAsync(database, projectId, Count, r => r.GetInt32(0), cancellationToken);
}
