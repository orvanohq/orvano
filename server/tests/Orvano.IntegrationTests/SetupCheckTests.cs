using System.Net;
using System.Net.Security;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Executor;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Setup;
using Orvano.Modules.Sites.Domains;
using Orvano.Modules.Sites.Setup;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0091: <c>GET /v1/setup/checks</c> end to end, with the DNS, the executor and the probe's network faked (never a
/// real name, server or certificate), the probe route on its host, and the access rules.
/// </summary>
public sealed class SetupCheckTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private const string Host = "orvano.test";
    private static readonly IPAddress Here = IPAddress.Parse("203.0.113.10");
    private static readonly IPAddress Old = IPAddress.Parse("198.51.100.7");

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private sealed record Setup(OrvanoAppFactory Host, string Owner, TestSession Admin, HttpClient Client, FakeDomainDns Dns, FakeExecutor Executor,
        RoutedTransport Probe) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.DisposeAsync();
        }
    }

    private async Task<Setup> StartAsync(IReadOnlyDictionary<string, string>? more = null, Action<IServiceCollection>? configure = null)
    {
        var dns = new FakeDomainDns();
        var executor = new FakeExecutor();
        var transport = new RoutedTransport();
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, more, services =>
        {
            services.AddSingleton<IDomainDns>(dns);
            services.Replace(ServiceDescriptor.Singleton<IExecutorClient>(executor));
            services.Replace(ServiceDescriptor.Singleton<IProbeTransport>(transport));
            configure?.Invoke(services);
        });
        transport.Host = host;
        return new Setup(host, owner, admin, host.Client(), dns, executor, transport);
    }

    private static async Task<JsonElement> ChecksAsync(Setup s, int? maxAge = 0, TestSession? session = null) =>
        await JsonAsync(await s.Client.SendAsync(Request(HttpMethod.Get, "/v1/setup/checks" + (maxAge is { } age ? $"?max_age={age}" : ""), session ?? s.Admin), Cancel),
            HttpStatusCode.OK, Cancel);

    private static JsonElement Check(JsonElement report, string id) => report.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("id").GetString() == id);

    private static (string Status, string Reason) Of(JsonElement report, string id)
    {
        var check = Check(report, id);
        return (check.GetProperty("status").GetString()!, check.GetProperty("reason").GetString()!);
    }

    // covers: AC-1, AC-2, AC-6, AC-10, AC-12, AC-13, AC-14, AC-15, AC-16
    [Fact]
    public async Task A_fresh_install_answers_every_check_in_order_with_its_fix()
    {
        await using var s = await StartAsync();
        var report = await ChecksAsync(s);

        Assert.Equal(["domain", "https", "function_runner", "database", "admin", "smtp", "sites_dns", "github"],
            report.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("id").GetString()));
        Assert.Equal(("attention", "no_records"), Of(report, "domain"));
        Assert.Equal("orvano.test has no A or AAAA record. Add an A record for orvano.test that points to this server's public address.",
            Check(report, "domain").GetProperty("detail").GetString());
        Assert.Equal(("attention", "waiting_for_domain"), Of(report, "https"));
        Assert.Equal(("passed", "ready"), Of(report, "function_runner"));
        Assert.Equal(("passed", "backup_pending"), Of(report, "database"));
        Assert.Contains("The first backup has not run yet.", Check(report, "database").GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(("passed", "admins_present"), Of(report, "admin"));
        Assert.EndsWith("is the instance admin.", Check(report, "admin").GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(("attention", "not_configured"), Of(report, "smtp"));
        Assert.Equal(("optional", "local"), Of(report, "sites_dns"));
        Assert.Equal(("optional", "not_connected"), Of(report, "github"));
        Assert.False(Check(report, "github").GetProperty("required").GetBoolean());
        Assert.Equal(6, report.GetProperty("required").GetInt32());
        Assert.Equal(3, report.GetProperty("passed").GetInt32());
        Assert.Empty(s.Probe.Calls);
    }

    // covers: AC-6, AC-7, AC-8, AC-9, AC-11
    [Fact]
    public async Task A_domain_that_reaches_this_server_passes_and_https_names_the_issuer()
    {
        await using var s = await StartAsync(new Dictionary<string, string> { ["Sites:BaseUrl"] = "https://sites.orvano.test" });
        s.Dns.PublishAddresses(Host, Here.ToString());
        s.Dns.PublishWildcard("sites.orvano.test", Host);
        s.Probe.Route(Here);

        var report = await ChecksAsync(s);

        Assert.Equal(("passed", "reaches_this_server"), Of(report, "domain"));
        Assert.Equal(("passed", "trusted"), Of(report, "https"));
        Assert.StartsWith("Let's Encrypt certificate, valid until ", Check(report, "https").GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(("passed", "wildcard_ok"), Of(report, "sites_dns"));

        // One probe per distinct address, at the instance host, never at a site name (AC-9).
        var call = Assert.Single(s.Probe.Calls);
        Assert.Equal((Here, 443, Host), (call.Target.Address, call.Target.Port, call.Target.Host));
        Assert.StartsWith(SetupProbe.PathPrefix, call.Path, StringComparison.Ordinal);
    }

    // covers: spec 0105, AC-14
    [Fact]
    public async Task A_console_host_of_its_own_is_looked_up_and_probed_under_its_own_name()
    {
        const string ConsoleName = "console.orvano.test";
        await using var s = await StartAsync(new Dictionary<string, string> { ["Api:ConsoleUrl"] = "https://" + ConsoleName });
        s.Dns.PublishAddresses(Host, Here.ToString());
        s.Probe.Route(Here);

        var before = await ChecksAsync(s);
        Assert.Equal(("attention", "no_records"), Of(before, "domain"));
        Assert.StartsWith(ConsoleName + " has no A or AAAA record.", Check(before, "domain").GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal(("attention", "waiting_for_domain"), Of(before, "https"));

        s.Dns.PublishAddresses(ConsoleName, Here.ToString());
        s.Probe.Calls.Clear();
        await Task.Delay(TimeSpan.FromSeconds(5.2), Cancel);
        var after = await ChecksAsync(s);
        Assert.Equal(("passed", "reaches_this_server"), Of(after, "domain"));
        Assert.Equal($"{Host} resolves to this server. {ConsoleName} resolves to this server.", Check(after, "domain").GetProperty("detail").GetString());
        Assert.Equal(("passed", "trusted"), Of(after, "https"));
        Assert.Contains(ConsoleName + ": Let's Encrypt certificate", Check(after, "https").GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.Equal([ConsoleName, Host], s.Probe.Calls.Select(c => c.Target.Host).Order(StringComparer.Ordinal));
    }

    // covers: AC-7, AC-10
    [Fact]
    public async Task Another_server_at_an_address_is_points_elsewhere_and_a_wildcard_away_from_here_offers_the_record()
    {
        await using var s = await StartAsync(new Dictionary<string, string>
        {
            ["Sites:BaseUrl"] = "https://sites.orvano.test",
            ["Sites:Domains:RoutingAddresses"] = Here.ToString(),
        });
        s.Dns.PublishAddresses(Host, Here.ToString(), Old.ToString());
        s.Dns.PublishAddresses("old.example.net", Old.ToString());
        s.Dns.PublishWildcard("sites.orvano.test", "old.example.net");
        s.Probe.Route(Here);
        s.Probe.Elsewhere(Old);

        var report = await ChecksAsync(s);

        Assert.Equal(("attention", "points_elsewhere"), Of(report, "domain"));
        Assert.Contains("198.51.100.7, which is not this server", Check(report, "domain").GetProperty("detail").GetString(), StringComparison.Ordinal);
        var sites = Check(report, "sites_dns");
        Assert.Equal(("attention", "points_elsewhere"), Of(report, "sites_dns"));
        var record = Assert.Single(sites.GetProperty("records").EnumerateArray());
        Assert.Equal(("*.sites.orvano.test", "A", "203.0.113.10"),
            (record.GetProperty("name").GetString(), record.GetProperty("type").GetString(), record.GetProperty("value").GetString()));
        Assert.Equal(2, s.Probe.Calls.Count);
    }

    // covers: AC-8
    [Fact]
    public async Task A_certificate_the_system_does_not_trust_is_untrusted_with_the_reason()
    {
        await using var s = await StartAsync();
        s.Dns.PublishAddresses(Host, Here.ToString());
        s.Probe.Route(Here, new ProbeCertificate(SslPolicyErrors.RemoteCertificateChainErrors, false, null, "orvano.test", DateTimeOffset.UtcNow.AddDays(300)));

        var report = await ChecksAsync(s);

        Assert.Equal(("passed", "reaches_this_server"), Of(report, "domain"));
        Assert.Equal(("attention", "untrusted"), Of(report, "https"));
        Assert.EndsWith("it is not signed by a public authority.", Check(report, "https").GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    // covers: AC-6
    [Fact]
    public async Task A_failed_lookup_is_lookup_failed_and_nothing_is_probed()
    {
        await using var s = await StartAsync();
        s.Dns.SetAddressAnswer(Host, false, AddressAnswer.Error);
        var report = await ChecksAsync(s);
        Assert.Equal(("attention", "lookup_failed"), Of(report, "domain"));
        Assert.Empty(s.Probe.Calls);
    }

    // covers: AC-12
    [Fact]
    public async Task An_unreachable_executor_or_docker_is_named()
    {
        await using var s = await StartAsync();
        s.Executor.Status = null;
        Assert.Equal(("attention", "executor_unreachable"), Of(await ChecksAsync(s), "function_runner"));

        await Task.Delay(TimeSpan.FromSeconds(5.2), Cancel);
        s.Executor.Status = FakeExecutor.ReadyStatus with { Docker = FakeExecutor.ReadyStatus.Docker with { Reachable = false, Supported = false } };
        Assert.Equal(("attention", "docker_unreachable"), Of(await ChecksAsync(s), "function_runner"));
    }

    // covers: AC-15
    [Fact]
    public async Task Smtp_signs_in_without_sending_and_a_closed_port_is_connect_failed()
    {
        await using var s = await StartAsync();
        await mailpit.Mailpit.Client.ClearAsync(Cancel);
        await s.Client.SaveSmtpAsync(s.Admin, PlainSettings(mailpit.Mailpit), Cancel);

        var report = await ChecksAsync(s);
        Assert.Equal(("passed", "signed_in"), Of(report, "smtp"));
        Assert.Equal($"Orvano connected to {mailpit.Mailpit.Host}:{mailpit.Mailpit.SmtpPort} (no encryption).", Check(report, "smtp").GetProperty("detail").GetString());
        Assert.Empty(await mailpit.Mailpit.Client.MessagesAsync(Cancel));

        await s.Client.SaveSmtpAsync(s.Admin, new { host = "127.0.0.1", port = 1, security = "none", from_address = "auth@orvano.example.com" }, Cancel);
        await Task.Delay(TimeSpan.FromSeconds(5.2), Cancel);
        Assert.Equal(("attention", "connect_failed"), Of(await ChecksAsync(s), "smtp"));
    }

    // covers: AC-15, AC-4
    [Fact]
    public async Task Smtp_with_a_wrong_password_is_auth_failed_and_the_password_is_nowhere()
    {
        await using var secured = await MailpitContainer.StartWithAuthAsync("right-password", Cancel);
        await using var s = await StartAsync(configure: TrustAnyCertificate);
        object Settings(string password) => new
        {
            host = "localhost",
            port = secured.SmtpPort,
            security = "starttls",
            username = "user",
            password,
            from_address = "auth@orvano.example.com",
        };
        await s.Client.SaveSmtpAsync(s.Admin, Settings("wrong-password"), Cancel);

        var report = await ChecksAsync(s);

        Assert.Equal(("attention", "auth_failed"), Of(report, "smtp"));
        var detail = Check(report, "smtp").GetProperty("detail").GetString()!;
        Assert.True(detail.Contains("535", StringComparison.Ordinal), detail);
        Assert.DoesNotContain("wrong-password", report.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(s.Host.Logs.Entries, e => e.Message.Contains("wrong-password", StringComparison.Ordinal));

        await s.Client.SaveSmtpAsync(s.Admin, Settings("right-password"), Cancel);
        await Task.Delay(TimeSpan.FromSeconds(5.2), Cancel);
        var signedIn = await ChecksAsync(s);
        Assert.Equal(("passed", "signed_in"), Of(signedIn, "smtp"));
        Assert.Equal($"Orvano signed in to localhost:{secured.SmtpPort} (STARTTLS).", Check(signedIn, "smtp").GetProperty("detail").GetString());
        Assert.Empty(await secured.Client.MessagesAsync(Cancel));
    }

    // covers: AC-5, AC-9
    [Fact]
    public async Task A_local_instance_with_a_public_sites_host_looks_nothing_up_and_says_why()
    {
        await using var s = await StartAsync(new Dictionary<string, string>
        {
            ["Api:PublicUrl"] = "http://localhost:8080",
            ["Sites:BaseUrl"] = "https://sites.orvano.test",
        });
        s.Dns.PublishWildcard("sites.orvano.test", Host);

        var report = await ChecksAsync(s);

        Assert.Equal(("optional", "local"), Of(report, "domain"));
        Assert.Equal(("optional", "instance_local"), Of(report, "sites_dns"));
        Assert.False(Check(report, "sites_dns").GetProperty("required").GetBoolean());
        Assert.Equal("Orvano runs on the local address localhost, so it cannot check *.sites.orvano.test yet. Check again once Orvano has a public domain.",
            Check(report, "sites_dns").GetProperty("detail").GetString());
        Assert.Equal(0, s.Dns.Lookups);
        Assert.Empty(s.Probe.Calls);
    }

    // covers: AC-2, AC-3
    [Fact]
    public async Task An_answer_is_reused_within_max_age_and_never_rerun_inside_the_minimum_interval()
    {
        await using var s = await StartAsync();
        var first = await ChecksAsync(s);
        var reused = await ChecksAsync(s, maxAge: null);
        var forced = await ChecksAsync(s, maxAge: 0);
        Assert.Equal(first.GetProperty("checked_at").GetString(), reused.GetProperty("checked_at").GetString());
        Assert.Equal(first.GetProperty("checked_at").GetString(), forced.GetProperty("checked_at").GetString());

        foreach (var age in new[] { "-1", "3601" })
        {
            await ApiTestHost.ProblemAsync(await s.Client.SendAsync(ContractCheck.Skip(Request(HttpMethod.Get, $"/v1/setup/checks?max_age={age}", s.Admin)), Cancel),
                HttpStatusCode.BadRequest, "request.validation_failed");
        }

        await ApiTestHost.ProblemAsync(await s.Client.SendAsync(ContractCheck.Skip(Request(HttpMethod.Get, "/v1/setup/checks?max_age=soon", s.Admin)), Cancel),
            HttpStatusCode.BadRequest, "request.invalid");
    }

    // covers: AC-4, AC-17
    [Fact]
    public async Task Only_admins_run_the_checks_and_a_run_writes_nothing()
    {
        await using var s = await StartAsync();
        var (_, developer) = await s.Host.JoinAsync(s.Admin, "developer", Cancel);
        var (_, viewer) = await s.Host.JoinAsync(s.Admin, "viewer", Cancel, email: "ada@orvano.example.com");
        var project = await s.Client.CreateProjectIdAsync(s.Admin, "Store", Cancel);
        var (_, key) = await s.Client.CreateKeyAsync(s.Admin, project, Cancel);
        var (_, agent) = await s.Client.IssueAgentTokenAsync(s.Admin, project, Cancel);
        await s.Host.Relay().RelayOnceAsync(Cancel);
        var writes = await ScalarAsync<long>(s.Owner,
            "SELECT (SELECT count(*) FROM core.audit_events) + (SELECT count(*) FROM core.outbox_events) + (SELECT count(*) FROM core.events)", Cancel);

        const string Path = "/v1/setup/checks";
        await ApiTestHost.ProblemAsync(await s.Client.SendAsync(Request(HttpMethod.Get, Path, developer), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ApiTestHost.ProblemAsync(await s.Client.SendAsync(Request(HttpMethod.Get, Path, viewer), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ApiTestHost.ProblemAsync(await s.Client.SendAsync(Request(HttpMethod.Get, Path, null), Cancel), HttpStatusCode.Unauthorized, "auth.required");
        await ApiTestHost.ProblemAsync(await s.Client.SendAsync(WithKey(HttpMethod.Get, Path, key), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ApiTestHost.ProblemAsync(await s.Client.SendAsync(AsAgent(HttpMethod.Get, Path, agent, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");

        await ChecksAsync(s);
        Assert.Equal(writes, await ScalarAsync<long>(s.Owner,
            "SELECT (SELECT count(*) FROM core.audit_events) + (SELECT count(*) FROM core.outbox_events) + (SELECT count(*) FROM core.events)", Cancel));
    }

    // covers: AC-11
    [Fact]
    public async Task The_probe_route_answers_only_on_the_instance_host_and_only_a_good_nonce()
    {
        await using var s = await StartAsync();
        var hash = s.Host.Services.GetRequiredService<IKeyedHash>();
        var nonce = SetupProbe.NewNonce();

        using var good = await s.Client.SendAsync(ContractCheck.Skip(new HttpRequestMessage(HttpMethod.Get, SetupProbe.PathOf(nonce))), Cancel);
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        Assert.Equal(SetupProbe.Answer(hash, nonce), await good.Content.ReadAsStringAsync(Cancel));
        Assert.Equal("text/plain", good.Content.Headers.ContentType?.MediaType);
        Assert.True(good.Headers.CacheControl?.NoStore);

        foreach (var bad in new[] { "short", nonce + "A", nonce[..^1] + "+" })
        {
            using var refused = await s.Client.SendAsync(ContractCheck.Skip(new HttpRequestMessage(HttpMethod.Get, SetupProbe.PathPrefix + Uri.EscapeDataString(bad))), Cancel);
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }

        using var onSite = await s.Client.SendAsync(ContractCheck.Skip(new HttpRequestMessage(HttpMethod.Get, $"http://docs.sites.test.localhost{SetupProbe.PathOf(nonce)}")), Cancel);
        Assert.Equal(HttpStatusCode.NotFound, onSite.StatusCode);
        Assert.DoesNotContain(SetupProbe.Answer(hash, nonce)!, await onSite.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);

        var marked = new HttpRequestMessage(HttpMethod.Get, $"http://shop.example.com{SetupProbe.PathOf(nonce)}");
        marked.Headers.Add(DomainServer.MarkerHeader, "1");
        using var onDomain = await s.Client.SendAsync(ContractCheck.Skip(marked), Cancel);
        Assert.Equal(HttpStatusCode.NotFound, onDomain.StatusCode);

        var contract = await JsonAsync(await s.Client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/v1/contract/openapi"), Cancel), HttpStatusCode.OK, Cancel);
        Assert.DoesNotContain(contract.GetProperty("paths").EnumerateObject(), path => path.Name.Contains("probe", StringComparison.Ordinal));
    }

    // covers: AC-2
    [Fact]
    public async Task A_check_id_no_source_answers_stops_startup()
    {
        await using var host = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), configureServices: services =>
        {
            foreach (var source in services.Where(d => d.ServiceType == typeof(SetupCheckSource)
                && ((SetupCheckSource)d.ImplementationInstance!).Ids.Contains("smtp")).ToList())
            {
                services.Remove(source);
            }
        });
        var failure = Record.Exception(() => host.CreateClient());
        Assert.NotNull(failure);
        Assert.Contains("smtp", failure.ToString(), StringComparison.Ordinal);
    }

    /// <summary>
    /// The probe's network: a routed address answers from this test host's own server, with the instance host in
    /// <c>Host</c> and the certificate the test chose; an elsewhere address answers some other server's page; any other
    /// address is not reached.
    /// </summary>
    private sealed class RoutedTransport : IProbeTransport
    {
        private readonly Dictionary<IPAddress, ProbeCertificate> _routed = [];
        private readonly HashSet<IPAddress> _elsewhere = [];

        public OrvanoAppFactory? Host { get; set; }

        public List<(ProbeTarget Target, string Path)> Calls { get; } = [];

        public static ProbeCertificate LetsEncrypt { get; } = new(SslPolicyErrors.None, false, "Let's Encrypt", "R11", DateTimeOffset.UtcNow.AddDays(60));

        public void Route(IPAddress address, ProbeCertificate? certificate = null) => _routed[address] = certificate ?? LetsEncrypt;

        public void Elsewhere(IPAddress address) => _elsewhere.Add(address);

        public async Task<ProbeExchange> GetAsync(ProbeTarget target, string path, CancellationToken cancellationToken)
        {
            lock (Calls)
            {
                Calls.Add((target, path));
            }

            if (_elsewhere.Contains(target.Address))
            {
                return new ProbeExchange(true, "<html>Welcome to nginx!</html>", LetsEncrypt);
            }

            if (!_routed.TryGetValue(target.Address, out var certificate))
            {
                throw new HttpRequestException("Connection refused.");
            }

            // The instance host as Host, which the test server treats like the API's own host.
            using var client = Host!.CreateClient();
            using var response = await client.SendAsync(ContractCheck.Skip(new HttpRequestMessage(HttpMethod.Get, path)), cancellationToken);
            return new ProbeExchange(true, await response.Content.ReadAsStringAsync(cancellationToken), certificate);
        }
    }
}
