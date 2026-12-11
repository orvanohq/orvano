using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace Orvano.Modules.Realtime.Inspector;

/// <summary>
/// The inspector's read slots on one process (spec 0050, AC-8): at most one read per account at a time, refused at
/// once when it is held, and at most <c>Realtime:MaxConcurrentInspectorReads</c> reads in all, waited for up to one
/// second.
/// </summary>
internal sealed class InspectorGate(IOptions<RealtimeOptions> options) : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(1);

    private readonly SemaphoreSlim _slots = new(options.Value.MaxConcurrentInspectorReads, options.Value.MaxConcurrentInspectorReads);
    private readonly ConcurrentDictionary<string, byte> _accounts = new(StringComparer.Ordinal);

    /// <summary>Takes the account's slot, then a process slot; null when either is not to be had. Dispose the answer to release both.</summary>
    public async Task<IDisposable?> TryEnterAsync(string account, CancellationToken cancellationToken)
    {
        if (!_accounts.TryAdd(account, 0))
        {
            return null;
        }

        try
        {
            if (await _slots.WaitAsync(Wait, cancellationToken).ConfigureAwait(false))
            {
                return new Lease(this, account);
            }
        }
        catch
        {
            _accounts.TryRemove(account, out _);
            throw;
        }

        _accounts.TryRemove(account, out _);
        return null;
    }

    public void Dispose() => _slots.Dispose();

    private sealed class Lease(InspectorGate gate, string account) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                gate._slots.Release();
                gate._accounts.TryRemove(account, out _);
            }
        }
    }
}
