using System.Diagnostics;
using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary><c>schema.stats</c>: every table's estimated row count for the console's table panel (spec 0037, AC-3).</summary>
public sealed class DbSchemaStatsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Estimates_follow_the_rows_in_schema_order_and_never_cross_projects()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["owner"]));
        await client.MigrateAsync(admin, project, CreateTable("authors"), AddColumn("authors", "name", "text"));
        var (other, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["owner"]), "Other");

        for (var i = 0; i < 3; i++)
        {
            await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/default/tables/notes/rows", admin, project, new { title = $"note {i}" }), Cancel), HttpStatusCode.Created, Cancel);
        }

        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/default/tables/notes/rows", admin, other, new { title = "elsewhere" }), Cancel), HttpStatusCode.Created, Cancel);

        var stats = await WaitForAsync(client, admin, project, s => Estimate(s, "notes") == 3);
        Assert.Equal(3, Estimate(stats, "notes"));
        var schema = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/default/schema", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(
            schema.GetProperty("tables").EnumerateArray().Select(t => t.GetProperty("name").GetString()),
            stats.GetProperty("tables").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        Assert.Equal(0, Estimate(stats, "authors"));

        var otherStats = await WaitForAsync(client, admin, other, s => Estimate(s, "notes") == 1);
        Assert.Equal(1, Estimate(otherStats, "notes"));
        Assert.Equal(["notes"], otherStats.GetProperty("tables").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Viewers_and_agents_with_database_read_get_it_and_an_empty_project_answers_no_tables()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var empty = await client.CreateProjectIdAsync(admin, "Empty", Cancel);

        var response = await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/default/schema/stats", admin, empty), Cancel);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal(0, (await JsonAsync(response, HttpStatusCode.OK, Cancel)).GetProperty("tables").GetArrayLength());

        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["owner"]));
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        Assert.Equal(1, (await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/default/schema/stats", viewer, project), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("tables").GetArrayLength());

        var (_, reader) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["database.read"]);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/db/default/schema/stats", reader, project), Cancel)).StatusCode);

        var (_, authOnly) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["auth.read"]);
        await ApiTestHost.ProblemAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/db/default/schema/stats", authOnly, project), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");
    }

    private static long Estimate(JsonElement stats, string table) =>
        stats.GetProperty("tables").EnumerateArray().Single(t => t.GetProperty("name").GetString() == table).GetProperty("row_estimate").GetInt64();

    /// <summary>
    /// Postgres flushes a backend's statistics shortly after its transaction ends (about a second, at most ten when the
    /// shared statistics are busy), so the test polls rather than reading once.
    /// </summary>
    private static async Task<JsonElement> WaitForAsync(HttpClient client, TestSession admin, string project, Func<JsonElement, bool> done)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var stats = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/default/schema/stats", admin, project), Cancel), HttpStatusCode.OK, Cancel);
            if (done(stats) || clock.Elapsed > TimeSpan.FromSeconds(20))
            {
                return stats;
            }

            await Task.Delay(250, Cancel);
        }
    }
}
