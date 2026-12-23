using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Orvano.Infrastructure.Api.RateLimiting;

namespace Orvano.Infrastructure.Api.Access;

/// <summary>
/// Bounds the database reads that refused credentials cost (spec 0010's review, moved and shared by spec 0013).
/// <c>Identify</c> runs before the rate limit, so without this a caller sending random cookies or keys would cost one
/// lookup per request with nothing counting it. Each client address (an IPv6 address counted by its <c>/64</c>, like
/// the rate limit) may have <see cref="MaxRejectedPerWindow"/> refused lookups per <see cref="Window"/>; past that its
/// credentials are not looked up until the window ends. Registered as seven keyed singletons, <see cref="Cookies"/>,
/// <see cref="ApiKeys"/>, <see cref="UserTokens"/> (spec 0016), <see cref="AccountTokens"/> (spec 0024), <see cref="CliTokens"/> (spec 0031), <see cref="AgentTokens"/> (spec 0033)
/// and <see cref="OAuthCodes"/> (spec 0063), each with its own counts.
/// <para>
/// Many callers can share one address (an app server, an office), so a credential this process accepted or issued in the
/// last day is remembered and looked up whatever its address did (spec 0101, AC-1). The memory only decides whether to
/// look: the lookup still decides who the caller is.
/// </para>
/// </summary>
public sealed class RejectionLimiter(TimeProvider time)
{
    /// <summary>The key of the session cookie limiter.</summary>
    public const string Cookies = "cookies";

    /// <summary>The key of the API key limiter.</summary>
    public const string ApiKeys = "api_keys";

    /// <summary>The key of the end user token limiter: access tokens and refresh tokens (spec 0016).</summary>
    public const string UserTokens = "user_tokens";

    /// <summary>The key of the console account token limiter: password reset links (spec 0024).</summary>
    public const string AccountTokens = "account_tokens";

    /// <summary>The key of the CLI login token limiter (spec 0031).</summary>
    public const string CliTokens = "cli_tokens";

    /// <summary>The key of the agent token limiter (spec 0033).</summary>
    public const string AgentTokens = "agent_tokens";

    /// <summary>The key of the OAuth code limiter: unknown codes at <c>/oauth/token</c> (spec 0063).</summary>
    public const string OAuthCodes = "oauth_codes";

    /// <summary>Refused lookups allowed per address per window.</summary>
    public const int MaxRejectedPerWindow = 60;

    /// <summary>The window, aligned to whole minutes of the clock.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private const int PruneAbove = 10_000;

    /// <summary>Remembered credentials per generation; two generations are kept, so at most twice this many.</summary>
    internal const int MaxRememberedPerGeneration = 25_000;

    /// <summary>How long a generation takes new credentials, so an unused one is forgotten within a day.</summary>
    internal static readonly TimeSpan GenerationLifetime = TimeSpan.FromHours(12);

    private readonly ConcurrentDictionary<string, Counter> _counters = new(StringComparer.Ordinal);
    private readonly byte[] _memoryKey = RandomNumberGenerator.GetBytes(32);
    private readonly Lock _memoryLock = new();
    private HashSet<UInt128> _current = [];
    private HashSet<UInt128> _previous = [];
    private DateTimeOffset _generationStart = time.GetUtcNow();

    /// <summary>
    /// Whether a credential from this address may be looked up now. <paramref name="credential"/> is its hash (or another
    /// value that names it), when the caller has one: a remembered one is always looked up.
    /// </summary>
    public bool Allows(IPAddress? address, ReadOnlySpan<byte> credential = default) =>
        HasRoom(address) || (!credential.IsEmpty && Remembers(credential));

    /// <summary>Remembers a credential that was just accepted or issued, by a keyed hash that never leaves this process.</summary>
    public void Remember(ReadOnlySpan<byte> credential)
    {
        var id = IdOf(credential);
        lock (_memoryLock)
        {
            Age();
            _previous.Remove(id);
            if (_current.Add(id) && _current.Count >= MaxRememberedPerGeneration)
            {
                Turn();
            }
        }
    }

    private bool HasRoom(IPAddress? address) =>
        !_counters.TryGetValue(CallerKeys.ForAddress(address), out var counter) || counter.WindowStart != CurrentWindow() || counter.Count < MaxRejectedPerWindow;

    /// <summary>Counts one refused lookup from this address, and forgets the refused credential.</summary>
    public void Rejected(IPAddress? address, ReadOnlySpan<byte> credential = default)
    {
        if (!credential.IsEmpty)
        {
            var id = IdOf(credential);
            lock (_memoryLock)
            {
                _current.Remove(id);
                _previous.Remove(id);
            }
        }

        var window = CurrentWindow();
        _counters.AddOrUpdate(CallerKeys.ForAddress(address), _ => new Counter(window, 1), (_, old) => old.WindowStart == window ? old with { Count = old.Count + 1 } : new Counter(window, 1));
        if (_counters.Count > PruneAbove)
        {
            foreach (var (key, counter) in _counters)
            {
                if (counter.WindowStart != window)
                {
                    _counters.TryRemove(key, out _);
                }
            }
        }
    }

    /// <summary>Whole seconds until the current window ends, at least 1: the <c>Retry-After</c> of a limited answer.</summary>
    public int SecondsToWindowEnd()
    {
        var now = time.GetUtcNow().UtcTicks;
        var end = ((now / Window.Ticks) + 1) * Window.Ticks;
        return Math.Max(1, (int)Math.Ceiling((end - now) / (double)TimeSpan.TicksPerSecond));
    }

    private long CurrentWindow() => time.GetUtcNow().UtcTicks / Window.Ticks;

    private bool Remembers(ReadOnlySpan<byte> credential)
    {
        var id = IdOf(credential);
        lock (_memoryLock)
        {
            Age();
            return _current.Contains(id) || _previous.Contains(id);
        }
    }

    private void Age()
    {
        if (time.GetUtcNow() - _generationStart >= GenerationLifetime)
        {
            Turn();
        }
    }

    private void Turn()
    {
        // After two idle lifetimes both generations are old, so neither survives.
        _previous = time.GetUtcNow() - _generationStart >= GenerationLifetime * 2 ? [] : _current;
        _current = [];
        _generationStart = time.GetUtcNow();
    }

    private UInt128 IdOf(ReadOnlySpan<byte> credential)
    {
        Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(_memoryKey, credential, hash);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(hash);
    }

    private sealed record Counter(long WindowStart, int Count);
}
