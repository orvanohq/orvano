using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Files;

/// <summary><see cref="IStorageTotals"/> (spec 0084, AC-5): the size and count of the project's <c>storage.files</c> rows, under its wall.</summary>
internal sealed class StorageTotalsReader(NpgsqlDataSource database) : IStorageTotals
{
    private const string Sum = "SELECT coalesce(sum(size), 0)::bigint, count(*) FROM storage.files WHERE project_id = $1";

    public Task<StorageTotals> MeasureAsync(ProjectId projectId, CancellationToken cancellationToken) =>
        WalledRead.SingleAsync(database, projectId, Sum, r => new StorageTotals(r.GetInt64(0), r.GetInt64(1)), cancellationToken);
}
