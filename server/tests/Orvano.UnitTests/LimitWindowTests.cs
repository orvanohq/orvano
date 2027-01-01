using System.Collections;
using System.Net;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Modules.Ai.OAuth;
using Orvano.Modules.Sites.Domains;
using Orvano.Modules.Sites.Serving;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>
/// A count kept per window holds for its whole window (spec 0097, SR-28): a request that read the clock in an earlier
/// window never resets the current one, and clearing old counts never removes one in use.
/// </summary>
public sealed class LimitWindowTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
    private static readonly IPAddress Caller = IPAddress.Parse("203.0.113.7");

    [Fact]
    public void A_refusal_from_an_earlier_window_never_resets_the_current_count()
    {
        var clock = new Clock(Now);
        var limiter = new RejectionLimiter(clock);
        Fill(limiter);
        Assert.False(limiter.Allows(Caller));

        clock.Now = Now.AddMinutes(-1);
        limiter.Rejected(Caller);

        clock.Now = Now;
        Assert.False(limiter.Allows(Caller));
        clock.Now = Now.AddMinutes(1);
        Assert.True(limiter.Allows(Caller));
    }

    [Fact]
    public void Clearing_old_refusals_from_an_earlier_window_keeps_the_current_counts()
    {
        var clock = new Clock(Now);
        var limiter = new RejectionLimiter(clock);
        Fill(limiter);
        for (var i = 0; i < 10_001; i++)
        {
            limiter.Rejected(Address(i));
        }

        clock.Now = Now.AddMinutes(-1);
        limiter.Rejected(Address(20_000));

        clock.Now = Now;
        Assert.False(limiter.Allows(Caller));
    }

    [Fact]
    public void A_domain_check_from_an_earlier_minute_never_resets_the_current_count()
    {
        var rate = new VerifyRate();
        var project = ProjectId.New();
        Assert.True(rate.TryTake(project, Now, 2, out _));
        Assert.True(rate.TryTake(project, Now, 2, out _));
        Assert.False(rate.TryTake(project, Now.AddSeconds(-1), 2, out var wait));
        Assert.Equal(TimeSpan.FromSeconds(61), wait);

        Assert.False(rate.TryTake(project, Now.AddSeconds(1), 2, out _));
        Assert.True(rate.TryTake(project, Now.AddMinutes(1), 2, out _));
    }

    [Fact]
    public void Clearing_old_fetch_counts_keeps_one_that_just_started_again()
    {
        var clock = new Clock(Now);
        var counter = new AddressWindowCounter(clock, TimeSpan.FromHours(1));
        var tracked = new WatchedAddress(Caller);
        Assert.True(counter.TryCount(tracked, 2));
        for (var i = 1; i < 100_000; i++)
        {
            Assert.True(counter.TryCount(Address(i), 2));
        }

        // The caller comes back between the read of its ended count and the removal.
        clock.Now = Now.AddHours(1);
        tracked.OnNextHash = () =>
        {
            Assert.True(counter.TryCount(Caller, 2));
            Assert.True(counter.TryCount(Caller, 2));
        };
        Assert.True(counter.TryCount(Address(200_000), 2));

        Assert.Null(tracked.OnNextHash);
        Assert.False(counter.TryCount(Caller, 2));
    }

    [Fact]
    public void Clearing_idle_sites_keeps_one_that_is_writing_its_notice()
    {
        var clock = new Clock(Now);
        var log = new CountingLog();
        var gate = new SiteNoticeGate(log, clock);
        var project = ProjectId.New();
        var site = SiteId.New();
        gate.CookiesDropped(project, site, "shop", 1);
        for (var i = 2; i < SiteNoticeGate.MaxSites; i++)
        {
            gate.CookiesDropped(project, SiteId.New(), "other", 1);
        }

        clock.Now = Now.AddMinutes(2);
        Thread? clearing = null;
        gate.ReservedLeftOut(project, site, "shop", new WatchedNames(() =>
        {
            clearing = new Thread(() =>
            {
                // The first fills the last place, so the second clears the idle sites.
                gate.CookiesDropped(project, SiteId.New(), "other", 1);
                gate.CookiesDropped(project, SiteId.New(), "other", 1);
            });
            clearing.Start();
            clearing.Join(TimeSpan.FromMilliseconds(500));
        }));
        clearing!.Join();

        var before = log.Written;
        gate.CookiesDropped(project, site, "shop", 1);
        Assert.Equal(before, log.Written);
    }

    private static void Fill(RejectionLimiter limiter)
    {
        for (var i = 0; i < RejectionLimiter.MaxRejectedPerWindow; i++)
        {
            limiter.Rejected(Caller);
        }
    }

    private static IPAddress Address(int i) => new([10, (byte)(i >> 16), (byte)(i >> 8), (byte)i]);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // Equal to the address it copies; runs a step the next time a dictionary looks it up.
    private sealed class WatchedAddress(IPAddress address) : IPAddress(address.GetAddressBytes())
    {
        public Action? OnNextHash { get; set; }

        public override bool Equals(object? comparand) => base.Equals(comparand);

        public override int GetHashCode()
        {
            var step = OnNextHash;
            OnNextHash = null;
            step?.Invoke();
            return base.GetHashCode();
        }
    }

    private sealed class WatchedNames(Action onRead) : IReadOnlyCollection<string>
    {
        public int Count => 1;

        public IEnumerator<string> GetEnumerator()
        {
            onRead();
            yield return "ORVANO_URL";
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class CountingLog : ITenantLog
    {
        private int _written;

        public int Written => _written;

        public void Write(TenantLogEntry entry) => Interlocked.Increment(ref _written);

        public void CountRateLimited(ProjectId projectId)
        {
        }
    }
}
