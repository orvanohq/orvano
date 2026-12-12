using System.Collections.Concurrent;
using System.Net;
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

    private readonly ConcurrentDictionary<string, Counter> _counters = new(StringComparer.Ordinal);

    /// <summary>Whether a credential from this address may be looked up now.</summary>
    public bool Allows(IPAddress? address) =>
        !_counters.TryGetValue(CallerKeys.ForAddress(address), out var counter) || counter.WindowStart != CurrentWindow() || counter.Count < MaxRejectedPerWindow;

    /// <summary>Counts one refused lookup from this address.</summary>
    public void Rejected(IPAddress? address)
    {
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

    private sealed record Counter(long WindowStart, int Count);
}
