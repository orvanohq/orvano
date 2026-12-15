using Orvano.Contracts;
using Orvano.Modules.Storage.Blobs;

namespace Orvano.Modules.Storage.Backups;

/// <summary>
/// <see cref="IStoreCheck"/> (spec 0092, AC-15 step 7): runs the startup store check (spec 0047) against the restored
/// database, so a store the backup does not match stops the restore with the same message startup would give.
/// </summary>
internal sealed class RestoreStoreCheck(StoreCheck check) : IStoreCheck
{
    public async Task<string?> CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            await check.RunAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (InvalidOperationException exception)
        {
            return exception.Message;
        }
    }
}
