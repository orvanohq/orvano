using System.Net;
using System.Net.Sockets;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Options;
using Orvano.Modules.Sites;
using Orvano.Modules.Sites.Domains;

namespace Orvano.IntegrationTests;

/// <summary>
/// The real <see cref="DomainDns"/> against a CoreDNS container (spec 0083, AC-7): a present record, other values only, a
/// CNAME at the challenge name, NXDOMAIN, more than 64 records (a truncated UDP answer the client retries over TCP), and a
/// server that never answers.
/// </summary>
public sealed class DomainDnsTests(CoreDnsFixture dns) : IClassFixture<CoreDnsFixture>
{
    private const string Token = "0123456789abcdefghjkmnpqrstvwxyz";

    [Fact]
    public async Task A_record_holding_the_token_is_present_even_split_into_strings()
    {
        using var lookup = Lookup(dns.Server);
        Assert.Equal(DnsAnswer.Present, await lookup.CheckAsync("present.test", Token, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_cname_at_the_challenge_name_is_followed_by_the_resolver()
    {
        using var lookup = Lookup(dns.Server);
        Assert.Equal(DnsAnswer.Present, await lookup.CheckAsync("alias.test", Token, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("other.test")]
    [InlineData("missing.test")]
    [InlineData("notxt.test")]
    public async Task Other_values_no_name_or_no_txt_record_is_missing(string domain)
    {
        using var lookup = Lookup(dns.Server);
        Assert.Equal(DnsAnswer.Missing, await lookup.CheckAsync(domain, Token, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task More_than_64_records_is_an_error()
    {
        using var lookup = Lookup(dns.Server);
        Assert.Equal(DnsAnswer.Error, await lookup.CheckAsync("many.test", Token, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_server_that_never_answers_is_an_error_after_the_timeout()
    {
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)silent.Client.LocalEndPoint!).Port;
        using var lookup = Lookup($"127.0.0.1:{port}", timeoutMs: 300);
        var started = DateTimeOffset.UtcNow;
        Assert.Equal(DnsAnswer.Error, await lookup.CheckAsync("present.test", Token, TestContext.Current.CancellationToken));
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    // covers: AC-7 (a resolver given by name is looked up at each check, so one that was unknown at first costs only that check)
    [Fact]
    public async Task A_resolver_given_by_name_is_looked_up_at_each_check()
    {
        var port = dns.Server[(dns.Server.LastIndexOf(':') + 1)..];
        using var named = Lookup($"localhost:{port}");
        Assert.Equal(DnsAnswer.Present, await named.CheckAsync("present.test", Token, TestContext.Current.CancellationToken));

        using var unknown = Lookup($"no-such-resolver.invalid:{port}");
        Assert.Equal(DnsAnswer.Error, await unknown.CheckAsync("present.test", Token, TestContext.Current.CancellationToken));
        Assert.Equal(DnsAnswer.Error, await unknown.CheckAsync("present.test", Token, TestContext.Current.CancellationToken));
    }

    private static DomainDns Lookup(string servers, int timeoutMs = 2_000) =>
        new(Options.Create(new SitesOptions { Domains = new SiteDomainOptions { Dns = new SiteDomainDnsOptions { Servers = servers, TimeoutMs = timeoutMs } } }));
}

/// <summary>One CoreDNS serving the zone <c>test.</c> from a file, on one host port for both UDP and TCP.</summary>
public sealed class CoreDnsFixture : IAsyncLifetime
{
    private const string Image = "coredns/coredns:1.12.4";

    private IContainer _container = null!;

    /// <summary><c>127.0.0.1:&lt;port&gt;</c>, for <c>Sites:Domains:Dns:Servers</c>.</summary>
    public string Server { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        var port = FreePort();
        var zone = new StringBuilder()
            .AppendLine("$ORIGIN test.")
            .AppendLine("@ 60 IN SOA ns.test. admin.test. 1 7200 3600 1209600 60")
            .AppendLine("@ 60 IN NS ns.test.")
            .AppendLine("ns 60 IN A 127.0.0.1")
            .AppendLine("_orvano-challenge.present 60 IN TXT \"unrelated\"")
            .AppendLine("_orvano-challenge.present 60 IN TXT \"orvano-verify=\" \"0123456789abcdefghjkmnpqrstvwxyz\"")
            .AppendLine("_orvano-challenge.other 60 IN TXT \"orvano-verify=00000000000000000000000000000000\"")
            .AppendLine("_orvano-challenge.alias 60 IN CNAME _orvano-challenge.present.test.")
            .AppendLine("notxt 60 IN A 127.0.0.1");
        for (var i = 0; i < 65; i++)
        {
            zone.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"_orvano-challenge.many 60 IN TXT \"record-{i}\"");
        }

        _container = new ContainerBuilder(Image)
            .WithResourceMapping(Encoding.UTF8.GetBytes(".:53 {\n  file /zones/db.test test.\n  errors\n}\n"), FilePath.Of("/Corefile"))
            .WithResourceMapping(Encoding.UTF8.GetBytes(zone.ToString()), FilePath.Of("/zones/db.test"))
            .WithCommand("-conf", "/Corefile")
            .WithPortBinding(port.ToString(System.Globalization.CultureInfo.InvariantCulture), "53/udp")
            .WithPortBinding(port.ToString(System.Globalization.CultureInfo.InvariantCulture), "53/tcp")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("CoreDNS-"))
            .Build();
        await _container.StartAsync();
        Server = $"127.0.0.1:{port}";
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
