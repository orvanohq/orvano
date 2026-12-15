using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Modules.Storage.Blobs;

namespace Orvano.Modules.Storage.Backups;

/// <summary>
/// The storage folder an instance backup archives (spec 0092, AC-2): <c>Storage:RootPath</c> without its work folder
/// <c>tmp/</c> and the transform cache <c>cache/</c>. On the S3 backend only what is still on disk, never the bucket.
/// </summary>
internal sealed class StorageBackedUpRoot(IOptions<StorageOptions> options) : IBackedUpRoot
{
    public string Role => "storage";

    public string Path => options.Value.RootPath;

    public IReadOnlyList<string> Excluded { get; } = [LocalBlobStore.TempFolder, "cache"];
}

/// <summary>The store's facts for a backup's manifest (spec 0092, AC-3): the backend and the store's own ID.</summary>
internal sealed class StoreIdentity(NpgsqlDataSource database, IOptions<StorageOptions> options) : IStoreIdentity
{
    public async Task<StoreFacts> ReadAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("SELECT id FROM storage.store_identity WHERE singleton");
        var id = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return new StoreFacts(options.Value.Backend, id is Guid guid ? guid : null);
    }
}
