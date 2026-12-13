using System.Collections.Concurrent;
using System.Net;

namespace Orvano.Modules.GitHub.Webhooks;

/// <summary>
/// A fixed one minute window per remote address (spec 0066, AC-3, AC-6): every request counts, not only refusals.
/// In memory per process; the table is cleared when it grows past <see cref="MaxTracked"/>, so it stays bounded.
/// </summary>
internal sealed class AddressLimiter(Func<int> limit, TimeProvider time)
{
    public const int MaxTracked = 100_000;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, Counter> _counters = new(StringComparer.Ordinal);

    /// <summary>Counts one request from <paramref name="address"/>; false when it passes the minute's limit.</summary>
    public bool Allows(IPAddress? address, out TimeSpan retryAfter)
    {
        var key = address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4().ToString() : address?.ToString() ?? "unknown";
        var now = time.GetUtcNow();
        if (_counters.Count > MaxTracked)
        {
            _counters.Clear();
        }

        var counter = _counters.GetOrAdd(key, _ => new Counter());
        lock (counter)
        {
            if (now - counter.Start >= Window)
            {
                counter.Start = now;
                counter.Count = 0;
            }

            counter.Count++;
            retryAfter = counter.Start + Window - now;
            if (retryAfter < TimeSpan.FromSeconds(1))
            {
                retryAfter = TimeSpan.FromSeconds(1);
            }

            return counter.Count <= limit();
        }
    }

    private sealed class Counter
    {
        public DateTimeOffset Start { get; set; } = DateTimeOffset.MinValue;

        public int Count { get; set; }
    }
}

/// <summary>The two limiters, one for the webhook and one for the callback.</summary>
internal sealed class GitHubLimiters(Microsoft.Extensions.Options.IOptionsMonitor<GitHubOptions> options, TimeProvider time)
{
    public AddressLimiter Webhook { get; } = new(() => options.CurrentValue.WebhookRateLimit, time);

    public AddressLimiter Callback { get; } = new(() => options.CurrentValue.CallbackRateLimit, time);
}
