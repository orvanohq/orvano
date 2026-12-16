using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Updates;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0095, AC-3: <c>GET /v1/updates/status</c> end to end against a scripted release feed (never GitHub): the answer,
/// the access rules, <c>max_age</c>, the minute gap, the check turned off, and that a read writes nothing.
/// </summary>
public sealed class UpdateStatusTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Feed = """
        [
          {"tag_name":"v0.5.0","draft":false,"prerelease":false,"published_at":"2026-12-14T09:00:00Z"},
          {"tag_name":"v0.6.0-beta.1","draft":false,"prerelease":true,"published_at":"2026-12-15T09:00:00Z"},
          {"tag_name":"v0.4.1","draft":false,"prerelease":false,"published_at":"2026-12-01T09:00:00Z"}
        ]
        """;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private sealed record Setup(OrvanoAppFactory Host, string Owner, TestSession Admin, HttpClient Client, FeedScript Feed) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.DisposeAsync();
        }
    }

    private async Task<Setup> StartAsync(IReadOnlyDictionary<string, string>? more = null)
    {
        var feed = new FeedScript();
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, more, services =>
        {
            services.Replace(ServiceDescriptor.Singleton(new UpdateCurrentVersion("0.4.1")));
            services.AddHttpClient(UpdateChecker.ClientName).ConfigurePrimaryHttpMessageHandler(() => new FeedHandler(feed));
        });
        return new Setup(host, owner, admin, host.Client(), feed);
    }

    private static async Task<JsonElement> StatusAsync(Setup s, int? maxAge = null) =>
        await JsonAsync(await s.Client.SendAsync(Request(HttpMethod.Get, "/v1/updates/status" + (maxAge is { } age ? $"?max_age={age}" : ""), s.Admin), Cancel),
            HttpStatusCode.OK, Cancel);

    // covers: AC-2, AC-3
    [Fact]
    public async Task An_admin_reads_the_newest_release_and_the_commands()
    {
        await using var s = await StartAsync();

        var status = await StatusAsync(s);

        Assert.Equal("0.4.1", status.GetProperty("current_version").GetString());
        Assert.Equal("on", status.GetProperty("check").GetString());
        Assert.Equal("update_available", status.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("reason").ValueKind);
        Assert.Equal(JsonValueKind.Null, status.GetProperty("last_error").ValueKind);
        var latest = status.GetProperty("latest");
        Assert.Equal("0.5.0", latest.GetProperty("version").GetString());
        Assert.False(latest.GetProperty("prerelease").GetBoolean());
        Assert.Equal("https://github.com/orvanohq/orvano/releases/tag/v0.5.0", latest.GetProperty("release_url").GetString());
        Assert.Equal(["curl -fsSL https://get.orvano.dev | sudo sh -s -- --version 0.5.0 --no-init", "sudo orvano server upgrade"],
            status.GetProperty("upgrade_commands").EnumerateArray().Select(c => c.GetString()));

        var request = Assert.Single(s.Feed.Requests);
        Assert.Equal(["Accept", "User-Agent", "X-GitHub-Api-Version"], request.Order(StringComparer.Ordinal));
    }

    // covers: AC-3
    [Fact]
    public async Task Max_age_reuses_the_result_and_a_forced_check_runs_at_most_once_a_minute()
    {
        await using var s = await StartAsync();
        var first = await StatusAsync(s, 0);
        var forced = await StatusAsync(s, 0);
        var reused = await StatusAsync(s);

        Assert.Single(s.Feed.Requests);
        Assert.Equal(first.GetProperty("checked_at").GetString(), forced.GetProperty("checked_at").GetString());
        Assert.Equal(first.GetProperty("checked_at").GetString(), reused.GetProperty("checked_at").GetString());

        foreach (var age in new[] { "-1", "86401" })
        {
            await ApiTestHost.ProblemAsync(await s.Client.SendAsync(ContractCheck.Skip(Request(HttpMethod.Get, $"/v1/updates/status?max_age={age}", s.Admin)), Cancel),
                HttpStatusCode.BadRequest, "request.validation_failed");
        }
    }

    // covers: AC-3
    [Fact]
    public async Task Only_admins_read_it_and_a_read_writes_nothing()
    {
        await using var s = await StartAsync();
        var (_, developer) = await s.Host.JoinAsync(s.Admin, "developer", Cancel);
        var project = await s.Client.CreateProjectIdAsync(s.Admin, "Store", Cancel);
        var (_, key) = await s.Client.CreateKeyAsync(s.Admin, project, Cancel);
        var (_, agent) = await s.Client.IssueAgentTokenAsync(s.Admin, project, Cancel);
        await s.Host.Relay().RelayOnceAsync(Cancel);
        const string Count = "SELECT (SELECT count(*) FROM core.audit_events) + (SELECT count(*) FROM core.outbox_events) + (SELECT count(*) FROM core.events)";
        var writes = await ScalarAsync<long>(s.Owner, Count, Cancel);

        const string Path = "/v1/updates/status";
        await ApiTestHost.ProblemAsync(await s.Client.SendAsync(Request(HttpMethod.Get, Path, developer), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ApiTestHost.ProblemAsync(await s.Client.SendAsync(Request(HttpMethod.Get, Path, null), Cancel), HttpStatusCode.Unauthorized, "auth.required");
        await ApiTestHost.ProblemAsync(await s.Client.SendAsync(WithKey(HttpMethod.Get, Path, key), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ApiTestHost.ProblemAsync(await s.Client.SendAsync(AsAgent(HttpMethod.Get, Path, agent, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        Assert.Empty(s.Feed.Requests);

        await StatusAsync(s);
        Assert.Equal(writes, await ScalarAsync<long>(s.Owner, Count, Cancel));
    }

    // covers: AC-1, AC-3
    [Fact]
    public async Task With_the_check_off_it_answers_unknown_and_sends_nothing()
    {
        await using var s = await StartAsync(new Dictionary<string, string> { ["Updates:CheckEnabled"] = "false" });

        var status = await StatusAsync(s, 0);

        Assert.Equal("off", status.GetProperty("check").GetString());
        Assert.Equal("unknown", status.GetProperty("status").GetString());
        Assert.Equal("check_off", status.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("latest").ValueKind);
        Assert.Empty(s.Feed.Requests);
    }

    // covers: AC-1
    [Fact]
    public async Task A_bad_feed_setting_stops_startup_naming_it()
    {
        await using var host = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string> { ["Updates:FeedUrl"] = "http://feed.example/" });

        var failure = host.StartupValidationFailure();

        Assert.NotNull(failure);
        Assert.Contains("Updates:FeedUrl", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>The scripted feed: every request's header names, and the list of releases as the answer.</summary>
    private sealed class FeedScript
    {
        public List<string[]> Requests { get; } = [];
    }

    private sealed class FeedHandler(FeedScript script) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (script)
            {
                script.Requests.Add([.. request.Headers.Select(h => h.Key)]);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed, Encoding.UTF8, "application/json") });
        }
    }
}
