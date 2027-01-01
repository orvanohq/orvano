using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Outbound;

namespace Orvano.UnitTests;

/// <summary>The server's own public addresses in the outbound guard (spec 0101, AC-3).</summary>
public sealed class OwnAddressesTests
{
    private static readonly IPAddress Public = IPAddress.Parse("198.51.101.7");

    private readonly Clock _time = new();
    private readonly NamedDns _dns = new() { ["hooks.example.com"] = [Public], ["elsewhere.example.com"] = [IPAddress.Parse("8.8.8.8")] };

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_name_or_literal_that_is_this_server_is_refused_and_another_public_one_is_not()
    {
        _dns["orvano.example.com"] = [Public, IPAddress.Parse("2606:4700::7")];
        var guard = Guard(o => o.AddOwnHost("orvano.example.com"));

        Assert.Equal(OutboundRefusal.AddressNotAllowed, await RefusalAsync(guard, "hooks.example.com"));
        Assert.Equal(OutboundRefusal.AddressNotAllowed, await RefusalAsync(guard, Public.ToString()));
        Assert.Equal(OutboundRefusal.AddressNotAllowed, await RefusalAsync(guard, "[2606:4700::7]"));
        Assert.Equal(OutboundRefusal.AddressNotAllowed, await RefusalAsync(guard, "[::ffff:198.51.101.7]"));
        Assert.Null(await RefusalAsync(guard, "elsewhere.example.com"));
    }

    [Fact]
    public async Task Nothing_connects_until_every_own_name_had_an_answer_and_no_such_name_is_one()
    {
        _dns["orvano.example.com"] = [Public];
        var guard = Guard(o =>
        {
            o.AddOwnHost("orvano.example.com");
            o.AddOwnHost("sites.example.com");
        });

        _dns.Down = "sites.example.com";
        Assert.Equal(OutboundRefusal.DnsFailed, await RefusalAsync(guard, "elsewhere.example.com"));

        _dns.Down = null;
        _time.Now += TimeSpan.FromSeconds(1);
        Assert.Null(await RefusalAsync(guard, "elsewhere.example.com"));
        Assert.Equal(OutboundRefusal.AddressNotAllowed, await RefusalAsync(guard, "hooks.example.com"));
    }

    [Fact]
    public async Task The_names_are_looked_up_again_after_a_minute_and_a_failed_lookup_keeps_the_last_answer()
    {
        _dns["orvano.example.com"] = [IPAddress.Parse("198.51.101.99")];
        var guard = Guard(o => o.AddOwnHost("orvano.example.com"));
        Assert.Null(await RefusalAsync(guard, "hooks.example.com"));

        _dns["orvano.example.com"] = [Public];
        _time.Now += TimeSpan.FromSeconds(59);
        Assert.Null(await RefusalAsync(guard, "hooks.example.com"));
        _time.Now += TimeSpan.FromSeconds(1);
        Assert.Equal(OutboundRefusal.AddressNotAllowed, await RefusalAsync(guard, "hooks.example.com"));

        _dns.Down = "orvano.example.com";
        _time.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(OutboundRefusal.AddressNotAllowed, await RefusalAsync(guard, "hooks.example.com"));
    }

    [Fact]
    public async Task The_setting_replaces_the_lookups_and_a_localhost_name_needs_none()
    {
        _dns.Down = "orvano.example.com";
        var set = Guard(o =>
        {
            o.AddOwnHost("orvano.example.com");
            o.OwnAddresses = $" {Public}, 2606:4700::7 ";
        });
        Assert.Equal(OutboundRefusal.AddressNotAllowed, await RefusalAsync(set, "hooks.example.com"));
        Assert.Null(await RefusalAsync(set, "elsewhere.example.com"));

        var local = Guard(o =>
        {
            o.AddOwnHost("localhost");
            o.AddOwnHost("sites.localhost");
        });
        Assert.Null(await RefusalAsync(local, "elsewhere.example.com"));
        Assert.DoesNotContain(_dns.Asked, name => name.EndsWith("localhost", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_read_of_the_interfaces_keeps_the_last_list_and_before_the_first_one_nothing_connects()
    {
        IReadOnlyList<IPAddress>? interfaces = null;
        var guard = Guard(_ => { }, () => interfaces);
        Assert.Equal(OutboundRefusal.DnsFailed, await RefusalAsync(guard, "elsewhere.example.com"));

        interfaces = [Public];
        _time.Now += TimeSpan.FromSeconds(1);
        Assert.Equal(OutboundRefusal.AddressNotAllowed, await RefusalAsync(guard, "hooks.example.com"));
        Assert.Null(await RefusalAsync(guard, "elsewhere.example.com"));

        interfaces = null;
        _time.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(OutboundRefusal.AddressNotAllowed, await RefusalAsync(guard, "hooks.example.com"));
        Assert.Null(await RefusalAsync(guard, "elsewhere.example.com"));

        interfaces = [];
        _time.Now += TimeSpan.FromMinutes(1);
        Assert.Null(await RefusalAsync(guard, "hooks.example.com"));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("192.0.2.1, 2001:db8::1", true)]
    [InlineData("192.0.2.1,orvano.example.com", false)]
    public void The_setting_takes_addresses_only(string value, bool valid) =>
        Assert.Equal(valid, new OutboundOptionsValidator().Validate(null, new OutboundOptions { OwnAddresses = value }).Succeeded);

    private GuardedConnector Guard(Action<OutboundOptions> configure, Func<IReadOnlyList<IPAddress>?>? interfaces = null)
    {
        var options = new OutboundOptions();
        configure(options);
        return new GuardedConnector(OutboundAddressRule.Strict, _dns, new OwnAddresses(Options.Create(options), _dns, _time, NullLogger<OwnAddresses>.Instance)
        {
            ReadInterfaces = interfaces ?? OutboundAddressRule.LocalAddresses,
        });
    }

    private static async Task<OutboundRefusal?> RefusalAsync(GuardedConnector guard, string host)
    {
        try
        {
            await guard.ResolveAsync(host, Cancel);
            return null;
        }
        catch (OutboundRefusedException refused)
        {
            return refused.Refusal;
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddYears(56);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class NamedDns : Dictionary<string, IPAddress[]>, IOutboundDns
    {
        public string? Down { get; set; }

        public List<string> Asked { get; } = [];

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            Asked.Add(host);
            return host == Down ? throw new SocketException((int)SocketError.TryAgain)
                : TryGetValue(host, out var found) ? Task.FromResult(found)
                : throw new SocketException((int)SocketError.HostNotFound);
        }
    }
}
