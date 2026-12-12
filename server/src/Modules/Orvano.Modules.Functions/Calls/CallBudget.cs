using Microsoft.Extensions.Options;

namespace Orvano.Modules.Functions.Calls;

/// <summary>
/// The call bodies one process holds at once (spec 0062, AC-2): every call in progress reserves its body size, or the cap
/// when it has no <c>Content-Length</c>, from <c>Functions:Calls:MaxInFlightBytes</c>. Singleton.
/// </summary>
internal sealed class CallBudget(IOptions<FunctionsOptions> options)
{
    private readonly Lock _gate = new();
    private long _held;

    /// <summary>A reservation of <paramref name="bytes"/>, or null when the budget cannot hold it (<c>503</c> <c>function_call.busy</c>).</summary>
    public IDisposable? TryReserve(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (_gate)
        {
            if (_held + bytes > options.Value.Calls.MaxInFlightBytes)
            {
                return null;
            }

            _held += bytes;
        }

        return new Reservation(this, bytes);
    }

    /// <summary>The bytes reserved now, for tests.</summary>
    public long Held
    {
        get
        {
            lock (_gate)
            {
                return _held;
            }
        }
    }

    private void Release(long bytes)
    {
        lock (_gate)
        {
            _held -= bytes;
        }
    }

    private sealed class Reservation(CallBudget budget, long bytes) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                budget.Release(bytes);
            }
        }
    }
}
