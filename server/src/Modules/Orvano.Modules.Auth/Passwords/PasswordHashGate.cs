using System.Diagnostics;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Secrets;

namespace Orvano.Modules.Auth.Passwords;

/// <summary>Every hashing slot is busy and the wait queue is full, or the wait passed its limit (spec 0010, "Hash limit").</summary>
internal sealed class AuthBusyException : Exception
{
    public AuthBusyException()
        : base("Too many password hashes are running.")
    {
    }

    public AuthBusyException(string message)
        : base(message)
    {
    }

    public AuthBusyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Runs every password hash under the hash limit (spec 0010, "Hash limit"): at most
/// <c>Auth:Password:MaxConcurrentHashes</c> at once, at most 8 times that many waiting, and a 10 second wait at most;
/// beyond either, <see cref="AuthBusyException"/>. A cancelled request leaves the queue. Also holds the dummy hash that
/// an unknown email is checked against, made once per process.
/// </summary>
internal sealed class PasswordHashGate : IDisposable
{
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(10);

    private readonly IPasswordHasher _hasher;
    private readonly AuthMetrics _metrics;
    private readonly SemaphoreSlim _slots;
    private readonly int _maxWaiting;
    private readonly Lazy<string> _dummy;
    private int _waiting;

    public PasswordHashGate(IPasswordHasher hasher, IOptions<AuthOptions> options, AuthMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(options);
        _hasher = hasher;
        _metrics = metrics;
        var max = options.Value.Password.MaxConcurrentHashes;
        _slots = new SemaphoreSlim(max, max);
        _maxWaiting = max * 8;
        _dummy = new Lazy<string>(() => _hasher.Hash(Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24))));
    }

    public Task<string> HashAsync(SecretValue password, CancellationToken cancellationToken) =>
        RunAsync("hash", () => _hasher.Hash(PasswordRules.Normalize(password)), cancellationToken);

    /// <summary>
    /// Checks a password against a stored hash. A password no hash can exist for (oversized, or with no normal form)
    /// is never normalized or hashed in full: it costs one dummy hash like any wrong password and is never valid.
    /// </summary>
    public async Task<PasswordCheck> VerifyAsync(SecretValue password, string stored, CancellationToken cancellationToken)
    {
        if (!PasswordRules.CanBeHashed(password))
        {
            _ = await RunAsync("verify", () => _hasher.Verify(StandIn, _dummy.Value), cancellationToken).ConfigureAwait(false);
            return default;
        }

        return await RunAsync("verify", () => _hasher.Verify(PasswordRules.Normalize(password), stored), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Checks the password against the dummy hash, so an unknown email costs one hash like a known one. Never valid.</summary>
    public async Task VerifyDummyAsync(SecretValue password, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(password);
        var checkedText = PasswordRules.CanBeHashed(password) ? PasswordRules.Normalize(password) : StandIn;
        _ = await RunAsync("verify", () => _hasher.Verify(checkedText, _dummy.Value), cancellationToken).ConfigureAwait(false);
    }

    // What a password no hash can exist for is checked as: the same work as a real one, against a hash it cannot match.
    private const string StandIn = "password stand in";

    public void Dispose() => _slots.Dispose();

    private async Task<T> RunAsync<T>(string operation, Func<T> work, CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref _waiting) > _maxWaiting + _slots.CurrentCount)
        {
            Interlocked.Decrement(ref _waiting);
            throw new AuthBusyException("The password hashing queue is full.");
        }

        bool entered;
        try
        {
            entered = await _slots.WaitAsync(MaxWait, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }

        if (!entered)
        {
            throw new AuthBusyException("A password hash waited too long for a slot.");
        }

        try
        {
            var started = Stopwatch.GetTimestamp();
            var result = await Task.Run(work, CancellationToken.None).ConfigureAwait(false);
            _metrics.HashDuration(operation, Stopwatch.GetElapsedTime(started));
            return result;
        }
        finally
        {
            _slots.Release();
        }
    }
}
