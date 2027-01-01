namespace Orvano.Modules.Auth.OAuth;

/// <summary>
/// Lets one callback at a time work on a flow (spec 0022, AC-6). The provider takes a code once, so a doubled callback
/// that ran beside the first one would be refused there and delete the flow the first one is about to authorize. It
/// waits here instead, holding no connection, and then reads what the first one left. A turn lives in this process's
/// memory and only while a callback holds it or waits for it.
/// </summary>
internal sealed class CallbackTurns
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Turn> _turns = new(StringComparer.Ordinal);

    /// <summary>Waits for the flow's turn; disposing the answer passes it on.</summary>
    public async Task<IDisposable> TakeAsync(byte[] stateHash, CancellationToken cancellationToken)
    {
        var turn = Join(Convert.ToHexStringLower(stateHash));
        try
        {
            await turn.Free.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Leave(turn);
            throw;
        }

        return new Held(this, turn);
    }

    private Turn Join(string key)
    {
        lock (_lock)
        {
            if (!_turns.TryGetValue(key, out var turn))
            {
                _turns[key] = turn = new Turn(key);
            }

            turn.Callbacks++;
            return turn;
        }
    }

    private void Leave(Turn turn)
    {
        lock (_lock)
        {
            if (--turn.Callbacks == 0)
            {
                _turns.Remove(turn.Key);
                turn.Dispose();
            }
        }
    }

    private sealed class Turn(string key) : IDisposable
    {
        public string Key { get; } = key;

        public SemaphoreSlim Free { get; } = new(1, 1);

        /// <summary>The callbacks that hold or wait for this turn, under the lock.</summary>
        public int Callbacks { get; set; }

        public void Dispose() => Free.Dispose();
    }

    private sealed class Held(CallbackTurns turns, Turn turn) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                turn.Free.Release();
                turns.Leave(turn);
            }
        }
    }
}
