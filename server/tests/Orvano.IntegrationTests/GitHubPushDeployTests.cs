using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.GitHubTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0066: from the manifest flow to a push that builds and deploys a linked function.</summary>
public sealed class GitHubPushDeployTests(PostgresFixture postgres, GitHubStubFixture github) : IClassFixture<PostgresFixture>, IClassFixture<GitHubStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // covers: AC-2, AC-3, AC-6, AC-7, AC-8, AC-9, AC-11, AC-13
    [Fact]
    public async Task A_push_to_a_linked_branch_builds_only_the_folder_and_deploys_it()
    {
        var stub = github.Stub;
        var executor = new FakeExecutor();
        var (host, _, admin) = await StartWithGitHubAsync(postgres, stub, executor);
        await using var _h = host;
        using var client = host.Client();
        await CreateAppAsync(client, admin, stub);

        var project = await client.CreateProjectIdAsync(admin, "Push", Cancel);
        await client.CreateFunctionAsync(admin, project);
        var first = GitHubStub.NewCommit();
        var repository = stub.AddRepository("acme/api", 9001, 77, "main", first, GitHubStub.Archive("acme/api", first,
            ("functions/hello/package.json", """{"name":"hello"}"""),
            ("functions/hello/index.js", "export default () => 'hi';"),
            ("functions/other/index.js", "export default () => 'no';"),
            ("README.md", "# api")));

        var link = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/github", admin, project,
            new { repository = "ACME/api", branch = "main", folder = "functions/hello" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(9001, link.GetProperty("repository_id").GetInt64());
        Assert.Equal("acme/api", link.GetProperty("repository").GetString());
        Assert.Equal(JsonValueKind.Null, link.GetProperty("last_build").ValueKind);

        var second = GitHubStub.NewCommit();
        repository.Branches["main"] = second;
        repository.Archives[second] = GitHubStub.Archive("acme/api", second,
            ("functions/hello/package.json", """{"name":"hello"}"""),
            ("functions/hello/index.js", "export default () => 'v2';"));
        using (var delivered = await client.SendAsync(stub.Delivery("push", GitHubStub.PushBody(repository, "main", second, ["functions/hello/index.js"])), Cancel))
        {
            var answer = await JsonAsync(delivered, HttpStatusCode.Accepted, Cancel);
            Assert.Equal("accepted", answer.GetProperty("status").GetString());
            Assert.Equal(1, answer.GetProperty("queued").GetInt32());
        }

        await host.RunBuildsAsync();
        await host.RunBuildsAsync();

        var built = Assert.Single(executor.Builds);
        Assert.Equal(["f index.js", "f package.json"], built.Entries().Where(e => e.StartsWith("f ", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.Equal("export default () => 'v2';", built.FileText("index.js"));

        var read = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello/github", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        var last = read.GetProperty("last_build");
        Assert.Equal(second, last.GetProperty("git_commit").GetString());
        Assert.Equal("succeeded", last.GetProperty("status").GetString());
        var build = await client.BuildAsync(admin, project, last.GetProperty("id").GetString()!);
        Assert.Equal(second, build.GetProperty("git").GetProperty("commit").GetString());
        Assert.Equal("main", build.GetProperty("git").GetProperty("branch").GetString());
        Assert.NotEqual(JsonValueKind.Null, build.GetProperty("deployment_id").ValueKind);

        // Every installation token the module asked for was narrowed and revoked, and the archive's second hop carried none.
        Assert.All(stub.Tokens, t => Assert.True(t.Revoked));
        Assert.Contains(stub.Calls, c => c.StartsWith("GET codeload/acme/api/", StringComparison.Ordinal) && c.EndsWith(" none", StringComparison.Ordinal));
    }
}
