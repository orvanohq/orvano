using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Domains;

/// <summary><see cref="IFailingDomains"/> (spec 0084, AC-5): the project's verified custom domains whose checks are failing, under its wall.</summary>
internal sealed class FailingDomainsReader(NpgsqlDataSource database) : IFailingDomains
{
    private const string Count =
        "SELECT count(*)::integer FROM sites.domains WHERE project_id = $1 AND status = 'verified' AND failing_since IS NOT NULL";

    public Task<int> CountAsync(ProjectId projectId, CancellationToken cancellationToken) =>
        WalledRead.SingleAsync(database, projectId, Count, r => r.GetInt32(0), cancellationToken);
}
