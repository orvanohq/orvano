using Npgsql;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Domains;

/// <summary>
/// Detaches domains whose site or function goes (spec 0083, AC-12), in the caller's transaction: each row's target set
/// null with its <c>domain.updated</c> event and audit row, the actor the caller's (a member for a site delete,
/// <c>system</c> for a job). The caller reads the host set again after its commit.
/// </summary>
internal sealed class DomainDetach(DomainChecks checks, DomainRoutes routes, TimeProvider time)
{
    public async Task DetachAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<DomainRow> rows, OrganizationId? organizationId,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        foreach (var row in rows)
        {
            var after = row with { SiteId = null, SiteName = null, DeploymentId = null, FunctionId = null, UpdatedAt = now };
            await DomainStore.SetTargetAsync(connection, transaction, after, cancellationToken).ConfigureAwait(false);
            await checks.WriteEventAsync(connection, transaction, DomainChanged.Updated, organizationId, row, after, null, now, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    public Task AfterCommitAsync(CancellationToken cancellationToken) => routes.RefreshAsync(cancellationToken);
}
