using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Contracts;
using Orvano.Modules.Storage.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Access;

/// <summary>
/// Answers <see cref="IBucketReadRules"/> (spec 0042) from <see cref="StorageAccess.RulesOf"/>, the one decision the file
/// endpoints use, so realtime never sees a file the REST API would hide. Reads every bucket under the project wall.
/// </summary>
internal sealed class BucketReadRules(IServiceScopeFactory scopes) : IBucketReadRules
{
    public async Task<IReadOnlyList<BucketReadRule>> GetAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<StorageDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = StorageSql.Raw(db, transaction);
        await StorageSql.UseProjectAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        var buckets = await db.Buckets.FromSql($"SELECT * FROM storage.buckets WHERE project_id = {projectId.Value}")
            .AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return [.. buckets.Select(bucket => new BucketReadRule(bucket.Id, bucket.Name, [.. StorageAccess.RulesOf(bucket).Read.Select(p => p.ToString())]))];
    }
}
