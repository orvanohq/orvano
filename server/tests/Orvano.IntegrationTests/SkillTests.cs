using System.Net;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Orvano.Wire.Api;
using Orvano.Wire.Skills;
using static Orvano.IntegrationTests.AgentTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0078 on the server: <c>skill.list</c> and <c>skill.get</c> for people, agents and keys, and the same text
/// through a real <c>/mcp</c> as the <c>get_skill</c> tool and the <c>orvano://skills/</c> resources.
/// </summary>
public sealed class SkillTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly SkillPack Pack = SkillPack.FromFiles(Directory.GetDirectories(Path.Combine(ContractCases.RepoRoot, "skills"))
        .Where(d => File.Exists(Path.Combine(d, SkillPack.FileName)))
        .ToDictionary(d => Path.GetFileName(d) + "/" + SkillPack.FileName, d => File.ReadAllText(Path.Combine(d, SkillPack.FileName))));

    // covers: AC-18, AC-19
    [Fact]
    public async Task A_viewer_and_an_agent_list_and_read_the_skills_and_a_key_is_refused()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Skills", Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);

        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/skills", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(string.IsNullOrEmpty(list.GetProperty("version").GetString()));
        var entries = list.GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(Pack.Skills.Select(s => s.Name), entries.Select(e => e.GetProperty("name").GetString()));
        Assert.All(entries, e => Assert.Equal("orvano://skills/" + e.GetProperty("name").GetString(), e.GetProperty("uri").GetString()));
        Assert.Equal(Pack.Find("orvano-email")!.Description, entries.Single(e => e.GetProperty("name").GetString() == "orvano-email").GetProperty("description").GetString());

        var skill = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/skills/orvano-realtime", viewer, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(["name", "description", "uri", "version", "markdown"], skill.EnumerateObject().Select(p => p.Name));
        Assert.Equal(Pack.Find("orvano-realtime")!.Markdown, skill.GetProperty("markdown").GetString());
        Assert.DoesNotContain("orvano-digest", skill.GetProperty("markdown").GetString(), StringComparison.Ordinal);

        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/skills/orvano-nope", viewer, project), Cancel), HttpStatusCode.NotFound, "skills.skill_not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/skills/Realtime", viewer, project), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/skills/orvano-" + new string('a', 60), viewer, project), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/skills", viewer, null), Cancel), HttpStatusCode.BadRequest, "project.required");

        // An agent needs no scope for the skills.
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.StorageRead], name: "Skills");
        var byAgent = await JsonAsync(await client.SendAsync(AsAgent(HttpMethod.Get, "/v1/skills/orvano-quickstart", agent), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(Pack.Find("orvano-quickstart")!.Markdown, byAgent.GetProperty("markdown").GetString());

        // A management read: a key of the project is refused.
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.DatabaseRead]);
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/skills", key), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
    }

    // covers: AC-20, AC-21, AC-22
    [Fact]
    public async Task Through_mcp_get_skill_and_the_skill_resources_answer_the_same_text()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Skills", Cancel);
        var (_, token) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.DatabaseRead], name: "Agent");
        var expected = Pack.Find("orvano-permissions")!.Markdown;

        await using var mcp = await host.McpAsync(token, Cancel);
        Assert.EndsWith("read the skill for the job with get_skill (start with orvano-quickstart), and call search_docs for how to questions.", mcp.ServerInstructions, StringComparison.Ordinal);

        var tool = (await mcp.ListToolsAsync(cancellationToken: Cancel)).Single(t => t.Name == "get_skill");
        Assert.Equal("Read an Orvano skill", tool.Title);
        Assert.All(Pack.Skills, s => Assert.Contains(s.Name, tool.Description, StringComparison.Ordinal));

        var called = await mcp.CallToolAsync("get_skill", new Dictionary<string, object?> { ["name"] = "orvano-permissions" }, cancellationToken: Cancel);
        Assert.NotEqual(true, called.IsError);
        using (var body = JsonDocument.Parse(Assert.IsType<TextContentBlock>(Assert.Single(called.Content)).Text))
        {
            Assert.Equal(expected, body.RootElement.GetProperty("markdown").GetString());
            Assert.Equal("orvano://skills/orvano-permissions", body.RootElement.GetProperty("uri").GetString());
        }

        var unknown = await mcp.CallToolAsync("get_skill", new Dictionary<string, object?> { ["name"] = "orvano-nope" }, cancellationToken: Cancel);
        Assert.True(unknown.IsError);
        Assert.Contains("skills.skill_not_found", Assert.IsType<TextContentBlock>(Assert.Single(unknown.Content)).Text, StringComparison.Ordinal);

        var listed = await mcp.ListResourcesAsync(cancellationToken: Cancel);
        var entry = listed.Single(r => r.Uri == "orvano://skills/orvano-permissions");
        Assert.Equal(("orvano-permissions", "Orvano skill orvano-permissions", "text/markdown"), (entry.Name, entry.Title, entry.MimeType));
        Assert.Equal(Pack.Find("orvano-permissions")!.Description, entry.Description);
        var skillEntries = listed.Where(r => r.Uri.StartsWith("orvano://skills/", StringComparison.Ordinal)).Select(r => r.Uri).ToList();
        Assert.Equal(Pack.Skills.Select(s => "orvano://skills/" + s.Name), skillEntries);
        Assert.Equal(skillEntries, listed.TakeLast(skillEntries.Count).Select(r => r.Uri));

        var template = (await mcp.ListResourceTemplatesAsync(cancellationToken: Cancel)).Single(t => t.UriTemplate == "orvano://skills/{name}");
        Assert.Equal("Orvano skill", template.Title);

        foreach (var uri in new[] { "orvano://skills/orvano-permissions", "orvano://skills/orvano%2Dpermissions#checklist" })
        {
            var read = await mcp.ReadResourceAsync(uri, cancellationToken: Cancel);
            var content = Assert.IsType<TextResourceContents>(Assert.Single(read.Contents));
            Assert.Equal(("orvano://skills/orvano-permissions", "text/markdown", expected), (content.Uri, content.MimeType, content.Text));
        }

        var missing = await Assert.ThrowsAsync<McpProtocolException>(() => mcp.ReadResourceAsync("orvano://skills/orvano-nope", cancellationToken: Cancel).AsTask());
        Assert.Equal(McpErrorCode.ResourceNotFound, missing.ErrorCode);
        Assert.EndsWith("No skill orvano-nope. Call get_skill's description or resources/list for the names.", missing.Message, StringComparison.Ordinal);
        var bad = await Assert.ThrowsAsync<McpProtocolException>(() => mcp.ReadResourceAsync("orvano://skills/..%2Fetc", cancellationToken: Cancel).AsTask());
        Assert.Equal(McpErrorCode.ResourceNotFound, bad.ErrorCode);
        Assert.EndsWith("No skill with that name. Call get_skill's description or resources/list for the names.", bad.Message, StringComparison.Ordinal);

        var prompt = await mcp.GetPromptAsync("scaffold_app", new Dictionary<string, object?> { ["framework"] = "next" }, cancellationToken: Cancel);
        Assert.Contains("1. Read the skill orvano-quickstart with get_skill, and the skill for each part you build.",
            Assert.IsType<TextContentBlock>(Assert.Single(prompt.Messages).Content).Text, StringComparison.Ordinal);
    }

    // covers: AC-20
    [Fact]
    public async Task A_cli_login_or_a_key_cannot_reach_mcp()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Skills", Cancel);
        var cli = await client.CliLoginAsync(admin, Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.DatabaseRead]);

        var call = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_skill","arguments":{"name":"orvano-quickstart"}}}""";
        foreach (var bearer in new[] { cli.Token, key, null })
        {
            using var answer = await client.SendAsync(McpRaw.Post(bearer, call), Cancel);
            await ApiTestHost.ProblemAsync(answer, HttpStatusCode.Unauthorized, "mcp.agent_token_required");
        }
    }
}
