using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0060 at Beta: the races the function row lock and the secrets lock settle. Every request runs at the same time
/// as its rivals; whatever order the locks give them, each answer is one the spec allows and the end state is whole.
/// </summary>
public sealed class FunctionDeploymentRaceTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const int Rounds = 4;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static async Task<string> SucceededBuildAsync(OrvanoAppFactory host, HttpClient client, TestSession admin, string project, bool deploy)
    {
        var queued = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, $"/hello/builds?deploy={(deploy ? "true" : "false")}", admin, project,
            content: SourceForm(NodeSource())), Cancel), HttpStatusCode.Created, Cancel);
        await host.RunBuildsAsync();
        return queued.GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> DeploymentsAsync(HttpClient client, TestSession admin, string project) =>
        (await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello/deployments", admin, project), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("data");

    private static async Task<(HttpStatusCode Status, string? Code)> AnswerAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync(Cancel);
        string? code = null;
        if (body.Length > 0 && (int)response.StatusCode >= 400)
        {
            code = JsonDocument.Parse(body).RootElement.GetProperty("code").GetString();
        }

        return (response.StatusCode, code);
    }

    // covers: AC-5, AC-12
    [Fact]
    public async Task Concurrent_activations_leave_exactly_one_active_deployment_and_a_whole_event_chain()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Activations", Cancel);
        await client.CreateFunctionAsync(admin, project);
        for (var i = 0; i < 3; i++)
        {
            await SucceededBuildAsync(host, client, admin, project, deploy: true);
        }

        var ids = (await DeploymentsAsync(client, admin, project)).EnumerateArray().Select(d => d.GetProperty("id").GetString()!).ToArray();
        Assert.Equal(3, ids.Length);

        var startActive = Assert.Single((await DeploymentsAsync(client, admin, project)).EnumerateArray(), d => d.GetProperty("active").GetBoolean())
            .GetProperty("id").GetString();
        var eventsBefore = (await FunctionPayloadsAsync(owner, project, "function_deployment.activated")).Count;

        for (var round = 0; round < Rounds; round++)
        {
            var answers = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
                client.SendAsync(Fn(HttpMethod.Post, $"/hello/deployments/{ids[i % ids.Length]}/activate", admin, project), Cancel)));
            Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.StatusCode));

            var list = await DeploymentsAsync(client, admin, project);
            var active = Assert.Single(list.EnumerateArray(), d => d.GetProperty("active").GetBoolean());
            var function = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, "/hello", admin, project), Cancel), HttpStatusCode.OK, Cancel);
            Assert.Equal(active.GetProperty("id").GetString(), function.GetProperty("active_deployment").GetProperty("id").GetString());
        }

        // The activations form one chain in log order: each names the one active before it, none names itself (an
        // activation of the active one writes nothing), and the last names the deployment that is active now.
        var chain = (await FunctionPayloadsAsync(owner, project, "function_deployment.activated")).Skip(eventsBefore)
            .Select(p => (Id: p.GetProperty("deployment_id").GetString(), Previous: p.GetProperty("previous_deployment_id").GetString())).ToList();
        Assert.NotEmpty(chain);
        var expected = startActive;
        foreach (var (id, previous) in chain)
        {
            Assert.Equal(expected, previous);
            Assert.NotEqual(previous, id);
            expected = id;
        }

        var finalActive = Assert.Single((await DeploymentsAsync(client, admin, project)).EnumerateArray(), d => d.GetProperty("active").GetBoolean());
        Assert.Equal(expected, finalActive.GetProperty("id").GetString());
    }

    // covers: AC-5, AC-6
    [Fact]
    public async Task Activating_and_deleting_one_deployment_at_once_ends_in_one_of_the_two_allowed_outcomes()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Activate or delete", Cancel);
        await client.CreateFunctionAsync(admin, project);
        await SucceededBuildAsync(host, client, admin, project, deploy: true);

        var activatedBefore = (await FunctionOutboxAsync(owner, project)).Count(e => e == "function_deployment.activated");
        var activatedWins = 0;
        var deleteWins = 0;
        for (var round = 0; round < Rounds * 2; round++)
        {
            var build = await SucceededBuildAsync(host, client, admin, project, deploy: false);
            var made = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "/hello/deployments", admin, project, new { build, activate = false }), Cancel),
                HttpStatusCode.Created, Cancel);
            var target = made.GetProperty("id").GetString()!;

            var activate = client.SendAsync(Fn(HttpMethod.Post, $"/hello/deployments/{target}/activate", admin, project), Cancel);
            var delete = client.SendAsync(Fn(HttpMethod.Delete, $"/hello/deployments/{target}", admin, project), Cancel);
            var (activateAnswer, deleteAnswer) = (await AnswerAsync(await activate), await AnswerAsync(await delete));

            var list = (await DeploymentsAsync(client, admin, project)).EnumerateArray().ToList();
            Assert.Single(list, d => d.GetProperty("active").GetBoolean());
            if (activateAnswer.Status == HttpStatusCode.OK)
            {
                // Activation took the lock first: the delete then saw an active deployment.
                Assert.Equal((HttpStatusCode.Conflict, "function_deployment.active"), deleteAnswer);
                Assert.Contains(list, d => d.GetProperty("id").GetString() == target && d.GetProperty("active").GetBoolean());
                activatedWins++;
            }
            else
            {
                // The delete took it first: the activation read the deployment again and found it gone, and so is its build.
                Assert.Equal((HttpStatusCode.NotFound, "function_deployment.not_found"), activateAnswer);
                Assert.Equal(HttpStatusCode.NoContent, deleteAnswer.Status);
                Assert.DoesNotContain(list, d => d.GetProperty("id").GetString() == target);
                Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Fn(HttpMethod.Get, $"/hello/builds/{build}", admin, project), Cancel)).StatusCode);
                deleteWins++;
            }
        }

        Assert.Equal(Rounds * 2, activatedWins + deleteWins);
        var events = await FunctionOutboxAsync(owner, project);
        Assert.Equal(activatedWins, events.Count(e => e == "function_deployment.activated") - activatedBefore);
        Assert.Equal(deleteWins, events.Count(e => e == "function_deployment.deleted"));
    }

    // covers: AC-4, AC-6
    [Fact]
    public async Task Creating_a_deployment_and_deleting_its_build_at_once_never_leave_a_deployment_without_a_build()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor());
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Create or delete", Cancel);
        await client.CreateFunctionAsync(admin, project);

        for (var round = 0; round < Rounds * 2; round++)
        {
            var build = await SucceededBuildAsync(host, client, admin, project, deploy: false);
            var create = client.SendAsync(Fn(HttpMethod.Post, "/hello/deployments", admin, project, new { build, activate = true }), Cancel);
            var delete = client.SendAsync(Fn(HttpMethod.Delete, $"/hello/builds/{build}", admin, project), Cancel);
            var (createAnswer, deleteAnswer) = (await AnswerAsync(await create), await AnswerAsync(await delete));

            var deployments = (await DeploymentsAsync(client, admin, project)).EnumerateArray().ToList();
            var buildStatus = (await client.SendAsync(Fn(HttpMethod.Get, $"/hello/builds/{build}", admin, project), Cancel)).StatusCode;
            if (createAnswer.Status == HttpStatusCode.Created)
            {
                Assert.Equal((HttpStatusCode.Conflict, "function_build.deployed"), deleteAnswer);
                Assert.Equal(HttpStatusCode.OK, buildStatus);
                Assert.Contains(deployments, d => d.GetProperty("build_id").GetString() == build);
            }
            else
            {
                Assert.Equal((HttpStatusCode.NotFound, "function_build.not_found"), createAnswer);
                Assert.Equal(HttpStatusCode.NoContent, deleteAnswer.Status);
                Assert.Equal(HttpStatusCode.NotFound, buildStatus);
                Assert.DoesNotContain(deployments, d => d.GetProperty("build_id").GetString() == build);
            }
        }

        // Every deployment still points at a build that exists.
        Assert.Equal(0L, await TenancyTestHelpers.ScalarAsync<long>(postgres.SuperuserFor(owner),
            "SELECT count(*) FROM functions.deployments d WHERE NOT EXISTS (SELECT 1 FROM functions.builds b WHERE b.id = d.build_id)", Cancel));
    }

    // covers: AC-7
    [Fact]
    public async Task Concurrent_secret_sets_never_pass_the_count_cap_and_one_name_is_created_once()
    {
        var (host, owner, admin) = await StartWithFunctionsAsync(postgres, new FakeExecutor(),
            new Dictionary<string, string> { ["Functions:Secrets:MaxPerProject"] = "3" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Secret races", Cancel);

        HttpRequestMessage Set(string name, string value) => InProject(HttpMethod.Post, "/v1/secrets", admin, project, new { name, value });

        // Eight new names at once against a cap of three.
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i => await AnswerAsync(await client.SendAsync(Set($"KEY_{i}", $"value-{i}"), Cancel))));
        Assert.Equal(3, answers.Count(a => a.Status == HttpStatusCode.OK));
        Assert.All(answers.Where(a => a.Status != HttpStatusCode.OK), a => Assert.Equal((HttpStatusCode.Conflict, "secret.limit_reached"), a));
        var listed = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/secrets", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(3, listed.GetProperty("data").GetArrayLength());

        // Free one place, then set one new name eight times at once: every set lands, the name is created once and
        // updated after, and the count stays at the cap.
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/secrets/{listed.GetProperty("data")[0].GetProperty("name").GetString()}",
            admin, project), Cancel)).StatusCode);
        var same = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i => await AnswerAsync(await client.SendAsync(Set("KEY_SAME", $"v{i}"), Cancel))));
        Assert.All(same, a => Assert.Equal(HttpStatusCode.OK, a.Status));

        var events = await FunctionOutboxAsync(owner, project);
        Assert.Equal(4, events.Count(e => e == "secret.created"));
        Assert.Equal(1, (await FunctionPayloadsAsync(owner, project, "secret.created")).Count(p => p.GetProperty("name").GetString() == "KEY_SAME"));
        var after = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/secrets", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(3, after.GetProperty("data").GetArrayLength());
    }
}
