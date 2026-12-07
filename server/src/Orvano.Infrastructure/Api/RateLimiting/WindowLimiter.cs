using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;

namespace Orvano.Infrastructure.Api.RateLimiting;

/// <summary>
/// A fixed window that starts at the partition's first request and lasts the window length (spec 0006, "Rate
/// limits"). Its lease carries the limit, the permits left and the time until the window ends, also on success.
/// Idle (so the partitioned limiter may drop it) only once its window is over.
/// </summary>
internal sealed class WindowLimiter(int limit, TimeSpan window, TimeProvider time) : RateLimiter
{
    private readonly Lock _lock = new();
    private DateTimeOffset? _start;
    private int _used;

    public override TimeSpan? IdleDuration
    {
        get
        {
            lock (_lock)
            {
                if (_start is not { } start)
                {
                    return TimeSpan.Zero;
                }

                var end = start + window;
                var now = time.GetUtcNow();
                return now < end ? null : now - end;
            }
        }
    }

    public override RateLimiterStatistics? GetStatistics()
    {
        lock (_lock)
        {
            return new RateLimiterStatistics { CurrentAvailablePermits = Math.Max(0, limit - _used) };
        }
    }

    protected override RateLimitLease AttemptAcquireCore(int permitCount)
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            if (_start is not { } start || now >= start + window)
            {
                start = now;
                _start = now;
                _used = 0;
            }

            var reset = start + window - now;
            if (_used + permitCount <= limit)
            {
                _used += permitCount;
                return new WindowLease(true, limit, limit - _used, reset);
            }

            return new WindowLease(false, limit, 0, reset);
        }
    }

    protected override ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken) =>
        ValueTask.FromResult(AttemptAcquireCore(permitCount));
}

/// <summary>A lease that always knows the limit, the permits left and the time until the window ends.</summary>
internal sealed class WindowLease(bool acquired, int limit, int remaining, TimeSpan reset) : RateLimitLease
{
    public override bool IsAcquired => acquired;

    public int Limit => limit;

    public int Remaining => remaining;

    /// <summary>Whole seconds until the window ends, rounded up, at least 1.</summary>
    public int ResetSeconds => Math.Max(1, (int)Math.Ceiling(reset.TotalSeconds));

    public override IEnumerable<string> MetadataNames => [MetadataName.RetryAfter.Name];

    public override bool TryGetMetadata(string metadataName, out object? metadata)
    {
        if (metadataName == MetadataName.RetryAfter.Name && !acquired)
        {
            metadata = TimeSpan.FromSeconds(ResetSeconds);
            return true;
        }

        metadata = null;
        return false;
    }
}

/// <summary>The caller keys shared by the rate limit, the anonymous idempotency scope and the auth limits (spec 0026).</summary>
public static class CallerKeys
{
    /// <summary><c>ip:&lt;address&gt;</c>, an IPv6 address cut to its first 64 bits; <c>ip:unknown</c> without one.</summary>
    public static string ForAddress(IPAddress? address)
    {
        if (address is null)
        {
            return "ip:unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            address = new IPAddress(bytes);
        }

        return "ip:" + address;
    }
}
