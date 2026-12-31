using System.Buffers.Text;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using Orvano.Contracts;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Sites.Domains;
using Orvano.Modules.Sites.Setup;

namespace Orvano.UnitTests.Sites;

/// <summary>The pure parts of spec 0091's host checks: the local rule (AC-5), the lookups (AC-6), the probe rules and verdicts (AC-7 to AC-9) and the nonce (AC-11).</summary>
public sealed class SetupHostCheckUnitTests
{
    private const string Host = "orvano.example.com";
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly IPAddress V4 = IPAddress.Parse("203.0.113.10");
    private static readonly IPAddress V6 = IPAddress.Parse("2001:db8::10");

    private static HostSetupChecks.Lookup Found(params IPAddress[] addresses) =>
        HostSetupChecks.Lookup.Of(DomainDns.Addresses([.. addresses.Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)]),
            DomainDns.Addresses([.. addresses.Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)]));

    private static ProbeResult R(IPAddress address, ProbeVerdict verdict, ProbeCertificate? certificate = null) => new(address, verdict, certificate);

    private static ProbeCertificate Trusted(string? organization = "Let's Encrypt", int days = 60) =>
        new(SslPolicyErrors.None, false, organization, organization is null ? "R11" : null, Now.AddDays(days));

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("orvano.localhost", true)]
    [InlineData("box.local", true)]
    [InlineData("orvano.internal", true)]
    [InlineData("nas.home.arpa", true)]
    [InlineData("host.localdomain", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("[::1]", true)]
    [InlineData("orvano.example.com", false)]
    [InlineData("orvano.test", false)]
    [InlineData("203.0.113.10", false)]
    [InlineData("localhost.example.com", false)]
    public void A_host_is_local_only_by_the_listed_rule(string host, bool local) => Assert.Equal(local, HostSetupChecks.IsLocal(host));

    [Fact]
    public void An_address_answer_is_found_missing_or_an_error_past_sixteen()
    {
        Assert.Equal(AddressAnswerKind.Missing, DomainDns.Addresses([]).Kind);
        Assert.Equal(AddressAnswerKind.Found, DomainDns.Addresses([.. Enumerable.Range(1, 16).Select(i => IPAddress.Parse($"203.0.113.{i}"))]).Kind);
        Assert.Equal(AddressAnswerKind.Error, DomainDns.Addresses([.. Enumerable.Range(1, 17).Select(i => IPAddress.Parse($"203.0.113.{i}"))]).Kind);
    }

    [Fact]
    public void A_lookup_keeps_ipv4_first_and_at_most_eight_addresses()
    {
        var v4 = DomainDns.Addresses([.. Enumerable.Range(1, 6).Select(i => IPAddress.Parse($"203.0.113.{i}"))]);
        var v6 = DomainDns.Addresses([.. Enumerable.Range(1, 6).Select(i => IPAddress.Parse($"2001:db8::{i}"))]);
        var lookup = HostSetupChecks.Lookup.Of(v4, v6);
        Assert.Equal(8, lookup.Addresses.Count);
        Assert.All(lookup.Addresses.Take(6), a => Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, a.AddressFamily));
        Assert.False(lookup.BothMissing);
        Assert.True(HostSetupChecks.Lookup.Of(AddressAnswer.Missing, AddressAnswer.Missing).BothMissing);
        Assert.True(HostSetupChecks.Lookup.Of(AddressAnswer.Error, AddressAnswer.Missing).HadError);
    }

    [Theory]
    [InlineData("127.0.0.1", "Loopback")]
    [InlineData("127.8.9.1", "Loopback")]
    [InlineData("::1", "Loopback")]
    [InlineData("::ffff:127.0.0.1", "Loopback")]
    [InlineData("0.0.0.0", "NotReached")]
    [InlineData("::", "NotReached")]
    [InlineData("224.0.0.1", "NotReached")]
    [InlineData("ff02::1", "NotReached")]
    [InlineData("169.254.169.254", "NotReached")]
    [InlineData("fe80::1", "NotReached")]
    [InlineData("255.255.255.255", "NotReached")]
    [InlineData("100.100.100.200", "NotReached")]
    [InlineData("fd00:ec2::254", "NotReached")]
    [InlineData("64:ff9b::a9fe:a9fe", "NotReached")]
    [InlineData("2002:a9fe:a9fe::1", "NotReached")]
    [InlineData("::169.254.169.254", "NotReached")]
    [InlineData("::ffff:169.254.169.254", "NotReached")]
    [InlineData("64:ff9b::7f00:1", "Loopback")]
    [InlineData("2002:7f00:1::", "Loopback")]
    [InlineData("::127.0.0.1", "Loopback")]
    public void Loopback_link_local_multicast_and_unspecified_addresses_are_never_probed(string address, string verdict) =>
        Assert.Equal(Enum.Parse<ProbeVerdict>(verdict), InstanceProbe.Screen(IPAddress.Parse(address)));

    [Theory]
    [InlineData("203.0.113.10")]
    [InlineData("10.0.0.5")]
    [InlineData("192.168.1.20")]
    [InlineData("172.16.4.4")]
    [InlineData("fd00::5")]
    [InlineData("2001:db8::10")]
    [InlineData("100.64.0.10")]
    [InlineData("64:ff9b::cb00:710a")]
    public void Public_and_private_addresses_are_probed(string address) => Assert.Null(InstanceProbe.Screen(IPAddress.Parse(address)));

    [Fact]
    public async Task The_probe_never_calls_the_transport_for_a_screened_address_and_matches_only_the_expected_answer()
    {
        var transport = new ScriptedTransport();
        var probe = new InstanceProbe(transport);
        var nonce = SetupProbe.NewNonce();
        Assert.Equal(ProbeVerdict.Loopback, (await probe.ProbeAsync(new ProbeTarget(IPAddress.Loopback, 443, Host), nonce, "x", CancellationToken.None)).Verdict);
        Assert.Empty(transport.Calls);

        transport.Answer = new ProbeExchange(true, "expected\n", Trusted());
        Assert.Equal(ProbeVerdict.Reached, (await probe.ProbeAsync(new ProbeTarget(V4, 443, Host), nonce, "expected", CancellationToken.None)).Verdict);
        Assert.Equal(SetupProbe.PathOf(nonce), Assert.Single(transport.Calls).Path);

        transport.Answer = new ProbeExchange(true, "<html>another server</html>", Trusted());
        var other = await probe.ProbeAsync(new ProbeTarget(V4, 443, Host), nonce, "expected", CancellationToken.None);
        Assert.Equal(ProbeVerdict.Other, other.Verdict);
        Assert.Null(other.Certificate);

        transport.Answer = null;
        Assert.Equal(ProbeVerdict.NotReached, (await probe.ProbeAsync(new ProbeTarget(V4, 443, Host), nonce, "expected", CancellationToken.None)).Verdict);
    }

    [Fact]
    public void The_nonce_is_43_base64url_characters_and_its_answer_is_the_keyed_hash()
    {
        var hash = new TestKeyedHash();
        var nonce = SetupProbe.NewNonce();
        Assert.Equal(SetupProbe.NonceLength, nonce.Length);
        var answer = SetupProbe.Answer(hash, nonce);
        Assert.Equal(Base64Url.EncodeToString(hash.Compute(SetupProbe.Purpose, Base64Url.DecodeFromChars(nonce))), answer);
        Assert.Equal(43, answer!.Length);
        Assert.NotEqual(answer, SetupProbe.Answer(hash, SetupProbe.NewNonce()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")] // 44
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+")] // not base64url
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")] // padding
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB")] // non canonical last character
    public void A_bad_nonce_has_no_answer(string nonce) => Assert.Null(SetupProbe.Answer(new TestKeyedHash(), nonce));

    [Fact]
    public void A_domain_that_reaches_this_server_passes_and_notes_addresses_not_reached()
    {
        var passed = HostSetupChecks.JudgeDomain(Host, 443, Found(V4), [R(V4, ProbeVerdict.Reached)], []);
        Assert.Equal((SetupCheckStatus.Passed, "reaches_this_server", "orvano.example.com resolves to this server."), (passed.Status, passed.Reason, passed.Detail));
        Assert.True(passed.Required);

        var partly = HostSetupChecks.JudgeDomain(Host, 443, Found(V4, V6), [R(V4, ProbeVerdict.Reached), R(V6, ProbeVerdict.NotReached)], []);
        Assert.Equal("reaches_this_server", partly.Reason);
        Assert.Contains("could not reach 2001:db8::10 from inside the server; IPv6 is often off inside Docker.", partly.Detail, StringComparison.Ordinal);
    }

    // covers: spec 0105, AC-14
    [Fact]
    public void Two_hosts_make_one_result_with_the_api_hosts_problem_first()
    {
        var good = HostSetupChecks.JudgeDomain(Host, 443, Found(V4), [R(V4, ProbeVerdict.Reached)], []);
        var badApi = HostSetupChecks.JudgeDomain(Host, 443, Found(V4), [R(V4, ProbeVerdict.Other)], []);
        var badConsole = HostSetupChecks.JudgeDomain("console.example.com", 443, Found(V4), [R(V4, ProbeVerdict.Other)], []);

        Assert.Same(badApi, HostSetupChecks.Both(badApi, badConsole, "both"));
        Assert.Same(badConsole, HostSetupChecks.Both(good, badConsole, "both"));
        Assert.Contains("console.example.com", badConsole.Detail, StringComparison.Ordinal);
        var passed = HostSetupChecks.Both(good, good, "both");
        Assert.Equal((SetupCheckStatus.Passed, "reaches_this_server", "both"), (passed.Status, passed.Reason, passed.Detail));
    }

    [Fact]
    public void A_loopback_or_other_answer_never_passes_even_beside_a_reached_address()
    {
        var loopback = HostSetupChecks.JudgeDomain(Host, 443, Found(V4, IPAddress.Loopback), [R(V4, ProbeVerdict.Reached), R(IPAddress.Loopback, ProbeVerdict.Loopback)], []);
        Assert.Equal((SetupCheckStatus.Attention, "loopback"), (loopback.Status, loopback.Reason));
        Assert.Contains("(127.0.0.1)", loopback.Detail, StringComparison.Ordinal);

        var old = IPAddress.Parse("198.51.100.7");
        var elsewhere = HostSetupChecks.JudgeDomain(Host, 443, Found(V4, old), [R(V4, ProbeVerdict.Reached), R(old, ProbeVerdict.Other)], []);
        Assert.Equal("points_elsewhere", elsewhere.Reason);
        Assert.Equal("orvano.example.com resolves to 198.51.100.7, which is not this server. Point it to this server, and remove any old A or AAAA record.", elsewhere.Detail);
    }

    [Fact]
    public void A_domain_nothing_answers_is_unreachable_with_the_port_and_the_hairpin_hint()
    {
        var result = HostSetupChecks.JudgeDomain(Host, 8443, Found(V4), [R(V4, ProbeVerdict.NotReached)], []);
        Assert.Equal("unreachable", result.Reason);
        Assert.Contains("203.0.113.10, but Orvano could not reach itself there on port 8443.", result.Detail, StringComparison.Ordinal);
        Assert.Contains("Some cloud networks do not let a server reach its own public address", result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void No_records_lists_the_routing_addresses_and_a_failed_lookup_is_lookup_failed()
    {
        var none = HostSetupChecks.Lookup.Of(AddressAnswer.Missing, AddressAnswer.Missing);
        var records = HostSetupChecks.JudgeDomain(Host, 443, none, [], [V4, V6]);
        Assert.Equal("no_records", records.Reason);
        Assert.Equal([new SetupDnsRecord(Host, "A", "203.0.113.10"), new SetupDnsRecord(Host, "AAAA", "2001:db8::10")], records.Records);

        var bare = HostSetupChecks.JudgeDomain(Host, 443, none, [], []);
        Assert.Empty(bare.Records);
        Assert.EndsWith("Add an A record for orvano.example.com that points to this server's public address.", bare.Detail, StringComparison.Ordinal);

        var failed = HostSetupChecks.JudgeDomain(Host, 443, HostSetupChecks.Lookup.Of(AddressAnswer.Error, AddressAnswer.Missing), [], [V4]);
        Assert.Equal(("lookup_failed", 0), (failed.Reason, failed.Records.Count));
    }

    [Fact]
    public void Https_names_the_issuer_and_says_caddy_renews_only_lets_encrypt()
    {
        var letsEncrypt = HostSetupChecks.JudgeHttps(Host, [R(V4, ProbeVerdict.Reached, Trusted())], Now);
        Assert.Equal((SetupCheckStatus.Passed, "trusted"), (letsEncrypt.Status, letsEncrypt.Reason));
        Assert.Equal("Let's Encrypt certificate, valid until 13 February 2027. Caddy renews it on its own.", letsEncrypt.Detail);

        var other = HostSetupChecks.JudgeHttps(Host, [R(V4, ProbeVerdict.Reached, Trusted("ZeroSSL"))], Now);
        Assert.Equal("ZeroSSL certificate, valid until 13 February 2027.", other.Detail);

        var unnamed = HostSetupChecks.JudgeHttps(Host, [R(V4, ProbeVerdict.Reached, new ProbeCertificate(SslPolicyErrors.None, false, null, null, Now.AddDays(60)))], Now);
        Assert.StartsWith("An unnamed issuer's certificate", unnamed.Detail, StringComparison.Ordinal);
        Assert.Empty(unnamed.Records);
    }

    [Fact]
    public void Https_is_expiring_under_fourteen_days_and_untrusted_on_any_policy_error()
    {
        Assert.Equal("expiring", HostSetupChecks.JudgeHttps(Host, [R(V4, ProbeVerdict.Reached, Trusted(days: 10))], Now).Reason);

        var mismatch = HostSetupChecks.JudgeHttps(Host, [R(V4, ProbeVerdict.Reached, Trusted() with { Errors = SslPolicyErrors.RemoteCertificateNameMismatch })], Now);
        Assert.Equal("untrusted", mismatch.Reason);
        Assert.EndsWith("the name does not match.", mismatch.Detail, StringComparison.Ordinal);

        var selfSigned = HostSetupChecks.JudgeHttps(Host, [R(V4, ProbeVerdict.Reached, Trusted(null) with { Errors = SslPolicyErrors.RemoteCertificateChainErrors })], Now);
        Assert.EndsWith("it is not signed by a public authority.", selfSigned.Detail, StringComparison.Ordinal);

        var expired = HostSetupChecks.JudgeHttps(Host, [R(V4, ProbeVerdict.Reached, Trusted(days: -1) with { Errors = SslPolicyErrors.RemoteCertificateChainErrors, TimeInvalid = true })], Now);
        Assert.EndsWith("it has expired.", expired.Detail, StringComparison.Ordinal);

        var waiting = HostSetupChecks.JudgeHttps(Host, [R(V4, ProbeVerdict.NotReached)], Now);
        Assert.Equal(("waiting_for_domain", "HTTPS is checked once orvano.example.com reaches this server."), (waiting.Reason, waiting.Detail));
    }

    [Fact]
    public void Sites_dns_passes_only_when_every_address_is_reached_and_always_offers_records_otherwise()
    {
        const string Sites = "sites.example.com";
        var ok = HostSetupChecks.JudgeSites(Sites, Found(V4), [R(V4, ProbeVerdict.Reached)], [V4], [], Host);
        Assert.Equal((SetupCheckStatus.Passed, "wildcard_ok", "*.sites.example.com points to this server."), (ok.Status, ok.Reason, ok.Detail));

        var none = HostSetupChecks.Lookup.Of(AddressAnswer.Missing, AddressAnswer.Missing);
        Assert.Equal([new SetupDnsRecord("*.sites.example.com", "A", "203.0.113.10")], HostSetupChecks.JudgeSites(Sites, none, [], [V4], [V6], Host).Records);
        Assert.Equal([new SetupDnsRecord("*.sites.example.com", "AAAA", "2001:db8::10")], HostSetupChecks.JudgeSites(Sites, none, [], [], [V6], Host).Records);
        var cname = HostSetupChecks.JudgeSites(Sites, none, [], [], [], Host);
        Assert.Equal(("no_wildcard", new SetupDnsRecord("*.sites.example.com", "CNAME", Host)), (cname.Reason, Assert.Single(cname.Records)));

        var old = IPAddress.Parse("198.51.100.7");
        Assert.Equal("points_elsewhere", HostSetupChecks.JudgeSites(Sites, Found(V4, old), [R(V4, ProbeVerdict.Reached), R(old, ProbeVerdict.Other)], [V4], [], Host).Reason);
        Assert.Equal("unreachable", HostSetupChecks.JudgeSites(Sites, Found(old), [R(old, ProbeVerdict.NotReached)], [V4], [], Host).Reason);
        Assert.Equal("lookup_failed", HostSetupChecks.JudgeSites(Sites, HostSetupChecks.Lookup.Of(AddressAnswer.Error, AddressAnswer.Missing), [], [V4], [], Host).Reason);
    }

    private sealed class ScriptedTransport : IProbeTransport
    {
        public List<(ProbeTarget Target, string Path)> Calls { get; } = [];

        public ProbeExchange? Answer { get; set; }

        public Task<ProbeExchange> GetAsync(ProbeTarget target, string path, CancellationToken cancellationToken)
        {
            Calls.Add((target, path));
            return Answer is { } answer ? Task.FromResult(answer) : throw new HttpRequestException("refused");
        }
    }

    private sealed class TestKeyedHash : IKeyedHash
    {
        private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);

        public byte[] Compute(string purpose, ReadOnlySpan<byte> data) => HMACSHA256.HashData(Key, (byte[])[.. Encoding.UTF8.GetBytes(purpose), .. data]);
    }
}
