using System.Net;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.CliTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.SqlTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Who may run <c>sql_query.run</c> (spec 0039, AC-17): developers and admins, by session or CLI login, and no one else.</summary>
public sealed class SqlConsoleAccessTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static object Body => new { sql = "SELECT 1" };

    [Fact]
    public async Task Only_developers_and_admins_run_sql_and_every_other_caller_is_refused() // covers: AC-17
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"]));
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel, email: "viewer@example.com");
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel, email: "developer@example.com");

        Assert.Equal([["1"]], RowsOf(await client.RunSqlAsync(admin, project, "SELECT 1")));
        Assert.Equal([["1"]], RowsOf(await client.RunSqlAsync(developer, project, "SELECT 1")));
        await client.SqlProblemAsync(viewer, project, "SELECT 1", HttpStatusCode.Forbidden, "auth.role_required");

        var anonymous = new HttpRequestMessage(HttpMethod.Post, "/v1/db/default/sql") { Content = System.Net.Http.Json.JsonContent.Create(Body) };
        anonymous.Headers.Add("Orvano-Project", project);
        await ApiTestHost.ProblemAsync(await client.SendAsync(anonymous, Cancel), HttpStatusCode.Unauthorized, "auth.required");

        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Post, "/v1/db/default/sql", key, json: Body), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");

        var user = await client.SignedInUserAsync(key, project, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/db/default/sql", user.AccessToken, project, Body), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");

        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: ["admin"]);
        var refused = await client.SendAsync(AsAgent(HttpMethod.Post, "/v1/db/default/sql", agent, project, Body), Cancel);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        await using (var mcp = await host.McpAsync(agent, Cancel))
        {
            Assert.DoesNotContain(await mcp.ListToolsAsync(cancellationToken: Cancel), t => t.Name.Contains("sql", StringComparison.Ordinal));
        }

        // A CLI login acts as its account: a developer's runs, a viewer's does not.
        var cli = await client.CliLoginAsync(developer, Cancel);
        var ran = await JsonAsync(await client.SendAsync(WithCli(HttpMethod.Post, "/v1/db/default/sql", cli.Token, Body, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal([["1"]], RowsOf(ran));
        var viewerCli = await client.CliLoginAsync(viewer, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithCli(HttpMethod.Post, "/v1/db/default/sql", viewerCli.Token, Body, project), Cancel), HttpStatusCode.Forbidden, "auth.role_required");

        // Three runs got through: admin, developer, the developer's CLI login.
        Assert.Equal(3, (await SqlAuditsAsync(owner, project)).Count);
    }

    [Fact]
    public async Task A_session_needs_the_csrf_header_and_a_project() // covers: AC-17
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);

        var noCsrf = Request(HttpMethod.Post, "/v1/db/default/sql", admin, Body, csrf: false);
        noCsrf.Headers.Add("Orvano-Project", project);
        await ApiTestHost.ProblemAsync(await client.SendAsync(noCsrf, Cancel), HttpStatusCode.Forbidden, "auth.csrf_failed");

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Post, "/v1/db/default/sql", admin, Body), Cancel), HttpStatusCode.BadRequest, "project.required");
    }
}
