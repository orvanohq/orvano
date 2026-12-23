using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Outbound;
using Orvano.Wire.Sandbox;

namespace Orvano.UnitTests;

/// <summary>Who a request came from (spec 0101, AC-1 and AC-14): the credential memory, the signed sandbox source and the named proxies.</summary>
public sealed class CallerAddressUnitTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";
    private static readonly IPAddress Shared = IPAddress.Parse("203.0.113.7");
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_remembered_credential_passes_a_full_limiter_and_an_unknown_one_does_not()
    {
        var limiter = new RejectionLimiter(new Clock(Now));
        var known = RandomNumberGenerator.GetBytes(32);
        limiter.Remember(known);
        Fill(limiter);

        Assert.True(limiter.Allows(Shared, known));
        Assert.False(limiter.Allows(Shared, RandomNumberGenerator.GetBytes(32)));
        Assert.False(limiter.Allows(Shared));

        // Refused once, it is unknown again.
        limiter.Rejected(Shared, known);
        Assert.False(limiter.Allows(Shared, known));
    }

    [Fact]
    public void A_credential_is_remembered_for_12_to_24_hours_after_its_last_use()
    {
        var clock = new Clock(Now);
        var limiter = new RejectionLimiter(clock);
        byte[] used = [1], unused = [2];
        limiter.Remember(used);
        limiter.Remember(unused);

        clock.Now += TimeSpan.FromHours(13);
        limiter.Remember(used);
        Fill(limiter);
        Assert.True(limiter.Allows(Shared, unused));

        clock.Now += TimeSpan.FromHours(12);
        Fill(limiter);
        Assert.True(limiter.Allows(Shared, used));
        Assert.False(limiter.Allows(Shared, unused));

        clock.Now += TimeSpan.FromDays(3);
        Fill(limiter);
        Assert.False(limiter.Allows(Shared, used));
    }

    [Fact]
    public void The_memory_is_bounded_and_drops_the_oldest_first()
    {
        var limiter = new RejectionLimiter(new Clock(Now));
        for (var i = 0; i < RejectionLimiter.MaxAcceptedPerGeneration * 2 + 1; i++)
        {
            limiter.Remember(BitConverter.GetBytes(i));
        }

        Fill(limiter);
        Assert.False(limiter.Allows(Shared, BitConverter.GetBytes(0)));
        Assert.True(limiter.Allows(Shared, BitConverter.GetBytes(RejectionLimiter.MaxAcceptedPerGeneration * 2)));
    }

    [Fact]
    public void Issued_links_and_states_never_push_out_an_accepted_credential()
    {
        var limiter = new RejectionLimiter(new Clock(Now));
        byte[] accepted = [1], issued = [2];
        limiter.Remember(accepted);
        for (var i = 0; i < RejectionLimiter.MaxIssuedPerGeneration * 2 + 1; i++)
        {
            limiter.RememberIssued(BitConverter.GetBytes(i));
        }

        limiter.RememberIssued(issued);
        Fill(limiter);
        Assert.True(limiter.Allows(Shared, accepted));
        Assert.True(limiter.Allows(Shared, issued));

        limiter.Forget(accepted);
        limiter.Rejected(Shared, issued);
        Assert.False(limiter.Allows(Shared, accepted));
        Assert.False(limiter.Allows(Shared, issued));
    }

    [Theory]
    [InlineData("10.210.4.1")]
    [InlineData("fd00::1")]
    public void The_signed_source_reads_back(string text)
    {
        var key = SandboxSource.DeriveKey(Token);
        var address = IPAddress.Parse(text);
        Assert.True(SandboxSource.TryRead(key, SandboxSource.Write(key, address, Now), Now.AddSeconds(59), out var read));
        Assert.Equal(address, read);
    }

    [Fact]
    public void A_source_that_is_forged_changed_or_old_is_refused()
    {
        var key = SandboxSource.DeriveKey(Token);
        var good = SandboxSource.Write(key, IPAddress.Parse("10.210.4.1"), Now);
        string?[] bad =
        [
            null, "", "v1.", "v1.10.210.4.1", good[..^1], good + "0", "v2" + good[2..],
            good.Replace("10.210.4.1", "10.210.8.1", StringComparison.Ordinal),
            SandboxSource.Write(SandboxSource.DeriveKey(Token + "x"), IPAddress.Parse("10.210.4.1"), Now),
            SandboxSource.Write(key, IPAddress.Parse("10.210.4.1"), Now.AddSeconds(-61)),
            SandboxSource.Write(key, IPAddress.Parse("10.210.4.1"), Now.AddSeconds(61)),
            new string('v', 5000),
        ];
        Assert.All(bad, value => Assert.False(SandboxSource.TryRead(key, value, Now, out _), value));
    }

    [Fact]
    public async Task A_proxy_that_moves_is_found_at_its_first_request_and_a_failed_lookup_keeps_the_last_answer()
    {
        var clock = new Clock(Now);
        var dns = new FakeDns { Answer = [IPAddress.Parse("172.20.0.2")] };
        var proxies = new ProxyHosts(Options.Create(new ApiOptions { ProxyHosts = "caddy" }), dns, clock, NullLogger<ProxyHosts>.Instance);

        Assert.True(await proxies.ContainsAsync(IPAddress.Parse("::ffff:172.20.0.2")));
        Assert.False(await proxies.ContainsAsync(IPAddress.Parse("172.20.0.9")));
        Assert.False(await proxies.ContainsAsync(null));
        Assert.Equal(1, dns.Lookups);

        // Restarted on another address: the first miss a second later looks again.
        dns.Answer = [IPAddress.Parse("172.20.0.9")];
        clock.Now += TimeSpan.FromSeconds(1);
        Assert.True(await proxies.ContainsAsync(IPAddress.Parse("172.20.0.9")));
        Assert.False(await proxies.ContainsAsync(IPAddress.Parse("172.20.0.2")));

        dns.Answer = null;
        clock.Now += TimeSpan.FromMinutes(5);
        Assert.False(await proxies.ContainsAsync(IPAddress.Parse("172.20.0.2")));
        Assert.True(await proxies.ContainsAsync(IPAddress.Parse("172.20.0.9")));
    }

    private static void Fill(RejectionLimiter limiter)
    {
        for (var i = 0; i < RejectionLimiter.MaxRejectedPerWindow; i++)
        {
            limiter.Rejected(Shared);
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeDns : IOutboundDns
    {
        public IPAddress[]? Answer { get; set; }

        public int Lookups { get; private set; }

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            Lookups++;
            return Answer is { } answer ? Task.FromResult(answer) : throw new SocketException((int)SocketError.TryAgain);
        }
    }
}
