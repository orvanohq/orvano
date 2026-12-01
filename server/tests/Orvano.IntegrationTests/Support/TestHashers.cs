using Orvano.Modules.Auth.Passwords;

namespace Orvano.IntegrationTests;

/// <summary>The real hasher, counting each call, and able to hold every call until released (spec 0010 test doubles).</summary>
internal sealed class TestHasher : IPasswordHasher, IDisposable
{
    private readonly Argon2idPasswordHasher _real = new();
    private readonly ManualResetEventSlim _open = new(initialState: true);
    private int _hashes;
    private int _verifies;
    private int _waiting;

    public int Hashes => Volatile.Read(ref _hashes);

    public int Verifies => Volatile.Read(ref _verifies);

    /// <summary>Calls inside the hasher right now, held or running.</summary>
    public int Inside => Volatile.Read(ref _waiting);

    public void Block() => _open.Reset();

    public void Release() => _open.Set();

    public string Hash(string normalizedPassword)
    {
        Interlocked.Increment(ref _hashes);
        Hold();
        return _real.Hash(normalizedPassword);
    }

    public PasswordCheck Verify(string normalizedPassword, string stored)
    {
        Interlocked.Increment(ref _verifies);
        Hold();
        return _real.Verify(normalizedPassword, stored);
    }

    public void Dispose() => _open.Dispose();

    private void Hold()
    {
        Interlocked.Increment(ref _waiting);
        try
        {
            _open.Wait(TimeSpan.FromSeconds(30));
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }
}
