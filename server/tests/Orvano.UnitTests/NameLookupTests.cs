using System.Net;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Outbound;
using Orvano.Modules.GitHub.Reachability;
using Orvano.Modules.Sites;
using Orvano.Modules.Sites.Domains;

namespace Orvano.UnitTests;

/// <summary>
/// A name lookup ends with its caller's limit (spec 0057, AC-13; spec 0066, AC-12; spec 0083, AC-7), although the system's
/// resolver goes on with a lookup it started: the lookup here never ends and never looks at its token.
/// </summary>
public sealed class NameLookupTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Task<IPAddress[]> Endless(string host, CancellationToken cancellationToken) => new TaskCompletionSource<IPAddress[]>().Task;

    private static CancellationTokenSource Soon()
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        source.CancelAfter(TimeSpan.FromMilliseconds(100));
        return source;
    }

    [Fact]
    public async Task The_outbound_guard_stops_waiting_for_a_lookup_at_its_limit()
    {
        using var limit = Soon();
        var connector = new GuardedConnector(OutboundAddressRule.Strict, new SystemOutboundDns { Lookup = Endless }, null);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connector.ResolveAsync("hooks.example.com", limit.Token).WaitAsync(Patience, Cancel));
    }

    [Fact]
    public async Task The_public_url_check_answers_unknown_when_the_lookup_outlasts_it()
    {
        var check = new PublicUrlCheck(Options.Create(new PublicUrlOptions { PublicUrl = "https://orvano.example.com" }), new SystemOutboundDns { Lookup = Endless });
        Assert.Equal(PublicUrlVerdict.Unknown, (await check.CheckAsync(Cancel).WaitAsync(Patience, Cancel)).Result);
    }

    [Fact]
    public async Task A_domain_lookup_stops_waiting_for_its_resolver_s_name()
    {
        using var limit = Soon();
        var options = new SitesOptions();
        options.Domains.Dns.Servers = "resolver.example.com";
        using var dns = new DomainDns(Options.Create(options)) { Lookup = Endless };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dns.ResolveAsync("app.example.com", false, limit.Token).WaitAsync(Patience, Cancel));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dns.CheckAsync("app.example.com", "token", limit.Token).WaitAsync(Patience, Cancel));
    }
}
