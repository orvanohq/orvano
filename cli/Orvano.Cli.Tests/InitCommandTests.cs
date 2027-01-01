using System.Text.Json.Nodes;
using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary><c>orvano init</c> through the fake API (spec 0079).</summary>
public sealed class InitCommandTests : IDisposable
{
    private const string Created = $$"""{"id":"{{TestCli.ProjectId}}","name":"blog","created_at":"2026-12-08T12:00:00Z"}""";
    private const string OtherId = "prj_01jf0000000000000000000099";

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    private string App => Path.Combine(_cli.Work, "app");

    private string Read(string path) => File.ReadAllText(Path.Combine(App, path));

    private static string Page(params string[] items) => $$"""{"data":[{{string.Join(",", items)}}],"next_cursor":null}""";

    /// <summary>The reads of <c>orvano pull</c> for a new, empty project.</summary>
    private void EmptyProject()
    {
        _cli.Api.On(HttpMethod.Get, "/v1/auth/sign_in_methods", 200, """{"password":true,"magic_link":true,"passcode":true,"sign_up":true}""");
        _cli.Api.On(HttpMethod.Get, "/v1/auth/security_settings", 200, """{"limits":{"sign_in_per_ip":{"max":30,"window_seconds":300,"default":true}},"sign_in_lock":{"max_failures":5,"window_seconds":900},"password_min_length":{"value":8,"default":true},"breached_password_check":{"value":true,"default":true}}""");
        foreach (var path in new[]
        {
            "/v1/oauth_providers?limit=100", "/v1/platforms?limit=100", "/v1/storage/buckets?limit=100", "/v1/realtime/room_rules?limit=100",
            "/v1/email/topics?limit=100", "/v1/topics?limit=100", "/v1/email/templates?limit=100", "/v1/templates?limit=100", "/v1/functions?limit=100", "/v1/secrets?limit=100", "/v1/webhooks?limit=100",
        })
        {
            _cli.Api.On(HttpMethod.Get, path, 200, Page());
        }

        _cli.Api.On(HttpMethod.Get, Answers.DatabaseList, 200, Answers.Databases());
        _cli.Api.On(HttpMethod.Get, "/v1/db/default/migrations?status=applied&limit=200", 200, Answers.Page());
    }

    /// <summary>A signed in person whose organization has <paramref name="projects"/>, and the create that answers <c>blog</c>.</summary>
    private void Person(params (string Id, string Name)[] projects)
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200", 200, Answers.Projects(projects));
        _cli.Api.On(HttpMethod.Post, "/v1/projects", 201, Created);
        EmptyProject();
    }

    private IReadOnlyList<Sent> Creates => _cli.Api.To(HttpMethod.Post, "/v1/projects");

    private static Dictionary<string, string> Actions(JsonNode result) =>
        result["files"]!.AsArray().ToDictionary(f => f!["path"]!.GetValue<string>(), f => f!["action"]!.GetValue<string>());

    [Fact]
    public async Task Init_exists_with_help()
    {
        // cli/commands.yaml lists operations only, and init has none of its own, so the command is pinned here.
        Assert.Equal(0, await _cli.RunAsync("init", "--help"));
        Assert.Contains("--template", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("--agent", _cli.Out, StringComparison.Ordinal);
    }

    // Spec 0079, AC-9: a conflict is found before the project is made.
    [Fact]
    public async Task A_file_where_a_folder_is_needed_stops_before_the_project_is_made()
    {
        Person();
        Directory.CreateDirectory(Path.Combine(_cli.Work, "app"));
        File.WriteAllText(Path.Combine(_cli.Work, "app", ".cursor"), "mine");

        Assert.Equal(7, await _cli.RunAsync("init", "app", "--new-project", "blog", "--agent", "--editor", "cursor", "--no-input", "--json"));

        Assert.Equal("cli.file_exists", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains(".cursor", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(Creates);
        Assert.Equal([".cursor"], Directory.EnumerateFileSystemEntries(Path.Combine(_cli.Work, "app")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_new_project_with_a_template_and_an_agent_gets_every_file()
    {
        Person();

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--new-project", "blog", "--template", "next", "--agent", "--editor", "claude", "--no-input", "--json"));

        var create = Assert.Single(Creates);
        Assert.Equal("blog", create.Json!["name"]!.GetValue<string>());
        Assert.NotNull(create.Header("Idempotency-Key"));
        var result = _cli.OutJson;
        Assert.False(result["dry_run"]!.GetValue<bool>());
        Assert.Equal(TestCli.ProjectId, result["project"]!["id"]!.GetValue<string>());
        Assert.True(result["project"]!["created"]!.GetValue<bool>());
        Assert.Equal("next", result["template"]!.GetValue<string>());
        Assert.Equal(["claude"], result["editors"]!.AsArray().Select(e => e!.GetValue<string>()));
        Assert.Equal(["npm install", "npm run dev", "Open http://localhost:3000 and sign up."], result["next_steps"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.NotNull(result["config"]);

        var actions = Actions(result);
        Assert.Equal("created", actions[".orvano/link.json"]);
        Assert.Equal("created", actions["orvano.json"]);
        Assert.Equal("created", actions["package.json"]);
        Assert.Equal("created", actions[".gitignore"]);
        Assert.Equal("created", actions["AGENTS.md"]);
        Assert.Equal("created", actions["CLAUDE.md"]);
        Assert.Equal("created", actions[".mcp.json"]);
        Assert.DoesNotContain("template.json", actions.Keys);
        Assert.DoesNotContain(actions.Keys, k => k.EndsWith(".tmpl", StringComparison.Ordinal) || k.Contains("dot_", StringComparison.Ordinal));

        var link = JsonNode.Parse(Read(".orvano/link.json"))!;
        Assert.Equal(TestCli.ProjectId, link["project_id"]!.GetValue<string>());
        Assert.Equal(TestCli.Url, link["url"]!.GetValue<string>());
        Assert.Equal("*\n", Read(".orvano/.gitignore"));
        Assert.Equal(1, JsonNode.Parse(Read("orvano.json"))!["version"]!.GetValue<int>());
        Assert.Contains("\"orvano\": \"1.2.3\"", Read("package.json"), StringComparison.Ordinal);
        Assert.Contains("\"name\": \"app\"", Read("package.json"), StringComparison.Ordinal);
        Assert.Contains($"\nNEXT_PUBLIC_ORVANO_URL={TestCli.Url}\nNEXT_PUBLIC_ORVANO_PROJECT={TestCli.ProjectId}\n", Read(".env.local"), StringComparison.Ordinal);
        Assert.StartsWith("<!-- orvano:start -->\n## Orvano\n", Read("AGENTS.md"), StringComparison.Ordinal);
        Assert.Contains("### Stack", Read("AGENTS.md"), StringComparison.Ordinal);
        // Spec 0078's installer appends its own block after init's (spec 0079, AC-18); each keeps the other's bytes.
        var agents = Read("AGENTS.md");
        Assert.Contains("<!-- orvano:end -->\n", agents, StringComparison.Ordinal);
        Assert.True(agents.IndexOf("<!-- orvano:end -->", StringComparison.Ordinal) < agents.IndexOf("<!-- orvano-skills:start", StringComparison.Ordinal), agents);
        Assert.EndsWith("<!-- orvano-skills:end -->\n", agents, StringComparison.Ordinal);
        Assert.Equal("This project's context for AI tools lives in AGENTS.md.\n\n@AGENTS.md\n", Read("CLAUDE.md"));
        Assert.Equal("{\n  \"mcpServers\": {\n    \"orvano\": {\n      \"command\": \"orvano\",\n      \"args\": [\n        \"mcp\"\n      ]\n    }\n  }\n}\n", Read(".mcp.json"));

        // The skills come from spec 0078's installer: Claude Code's folder plus the AGENTS.md target, under "skills".
        var skills = result["skills"]!;
        Assert.Equal(["claude", "agents"], skills["agents"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.True(File.Exists(Path.Combine(App, ".claude", "skills", "orvano-quickstart", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(App, ".agents", "skills", "orvano-quickstart", "SKILL.md")));
        Assert.All(skills["files"]!.AsArray(), f => Assert.Equal("installed", f!["action"]!.GetValue<string>()));

        // No token reaches any file init wrote.
        foreach (var file in Directory.EnumerateFiles(App, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain(TestCli.Token, File.ReadAllText(file), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Running_the_same_init_again_changes_nothing()
    {
        // The first run creates without listing; the rerun finds the project through the link and the list.
        Person((TestCli.ProjectId, "blog"));
        string[] args = ["init", "app", "--new-project", "blog", "--template", "dart", "--agent", "--editor", "claude,codex,cursor,copilot,gemini", "--no-input", "--json"];
        Assert.Equal(0, await _cli.RunAsync(args));
        var before = Directory.EnumerateFiles(App, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText);

        var code = await _cli.RunAsync(args);
        Assert.True(code == 0, _cli.Error);

        Assert.Single(Creates);
        Assert.False(_cli.OutJson["project"]!["created"]!.GetValue<bool>());
        var actions = Actions(_cli.OutJson);
        Assert.Equal("kept", actions["orvano.json"]);
        Assert.All(actions.Where(a => a.Key != "orvano.json"), a => Assert.Equal("unchanged", a.Value));
        Assert.Equal(before, Directory.EnumerateFiles(App, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllText));
        Assert.Null(_cli.OutJson["config"]);
    }

    [Fact]
    public async Task A_conflicting_file_stops_the_run_before_the_create_and_force_replaces_it()
    {
        Person();
        Directory.CreateDirectory(App);
        File.WriteAllText(Path.Combine(App, "package.json"), "{\"name\":\"mine\"}\n");

        Assert.Equal(7, await _cli.RunAsync("init", "app", "--new-project", "blog", "--template", "next", "--no-input", "--json"));

        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.file_exists", error["code"]!.GetValue<string>());
        Assert.Contains("package.json", error["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("--force", error["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(Creates);
        Assert.Equal(["package.json"], Directory.EnumerateFileSystemEntries(App).Select(Path.GetFileName));

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--new-project", "blog", "--template", "next", "--force", "--no-input", "--json"));
        Assert.Equal("replaced", Actions(_cli.OutJson)["package.json"]);
        Assert.Contains("\"orvano\": \"1.2.3\"", Read("package.json"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_folder_where_a_template_file_goes_is_a_conflict_even_with_force()
    {
        Person((TestCli.ProjectId, "blog"));
        Directory.CreateDirectory(Path.Combine(App, "proxy.ts"));

        Assert.Equal(7, await _cli.RunAsync("init", "app", "--project", "blog", "--template", "next", "--force", "--no-input"));

        Assert.Contains("proxy.ts", _cli.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(App, ".orvano", "link.json")));
    }

    [Fact]
    public async Task A_template_holding_the_project_id_conflicts_before_the_project_exists()
    {
        Person();
        Directory.CreateDirectory(App);
        File.WriteAllText(Path.Combine(App, ".env.local"), $"NEXT_PUBLIC_ORVANO_URL={TestCli.Url}\nNEXT_PUBLIC_ORVANO_PROJECT=prj_00000000000000000000000000\n");

        Assert.Equal(7, await _cli.RunAsync("init", "app", "--new-project", "blog", "--template", "next", "--no-input"));

        Assert.Contains(".env.local", _cli.Error, StringComparison.Ordinal);
        Assert.Empty(Creates);
    }

    [Fact]
    public async Task An_existing_gitignore_gets_only_the_missing_lines()
    {
        Person((TestCli.ProjectId, "blog"));
        Directory.CreateDirectory(App);
        File.WriteAllText(Path.Combine(App, ".gitignore"), "node_modules\r\n.next\r\n");

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--project", "blog", "--template", "next", "--no-input", "--json"));

        Assert.Equal("updated", Actions(_cli.OutJson)[".gitignore"]);
        var text = Read(".gitignore");
        Assert.StartsWith("node_modules\r\n.next\r\n\r\n# Added by orvano init (next)\r\n", text, StringComparison.Ordinal);
        Assert.Contains(".env*.local\r\n", text, StringComparison.Ordinal);
        Assert.Single(text.Split('\n'), l => l.TrimEnd('\r') == "node_modules");

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--project", "blog", "--template", "next", "--no-input", "--json"));
        Assert.Equal("unchanged", Actions(_cli.OutJson)[".gitignore"]);
    }

    [Fact]
    public async Task A_link_to_another_project_is_a_conflict_until_force()
    {
        Person((TestCli.ProjectId, "blog"), (OtherId, "shop"));
        Directory.CreateDirectory(Path.Combine(App, ".orvano"));
        File.WriteAllText(Path.Combine(App, ".orvano", "link.json"),
            new JsonObject { ["version"] = 1, ["url"] = TestCli.Url, ["project_id"] = OtherId, ["project_name"] = "shop" }.ToJsonString());

        Assert.Equal(7, await _cli.RunAsync("init", "app", "--project", "blog", "--no-input", "--json"));
        Assert.Contains("shop", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(App, "orvano.json")));

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--project", "blog", "--force", "--no-input", "--json"));
        Assert.Equal("replaced", Actions(_cli.OutJson)[".orvano/link.json"]);
        Assert.Equal(TestCli.ProjectId, JsonNode.Parse(Read(".orvano/link.json"))!["project_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_rerun_keeps_the_linked_project_and_a_gone_one_is_not_found()
    {
        Person((TestCli.ProjectId, "blog"));
        Assert.Equal(0, await _cli.RunAsync("init", "app", "--project", "blog", "--no-input"));
        Assert.Equal(0, await _cli.RunAsync("init", "app", "--no-input", "--json"));
        Assert.Equal(TestCli.ProjectId, _cli.OutJson["project"]!["id"]!.GetValue<string>());

        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200", 200, Answers.Projects((OtherId, "shop")));
        Assert.Equal(5, await _cli.RunAsync("init", "app", "--no-input", "--json"));
        Assert.Equal("cli.project_not_found", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains("--new-project", _cli.ErrorJson["error"]!["hint"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_existing_orvano_json_is_kept_and_force_replaces_it()
    {
        Person((TestCli.ProjectId, "blog"));
        Directory.CreateDirectory(App);
        File.WriteAllText(Path.Combine(App, "orvano.json"), "{ \"version\": 1 }\n");

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--project", "blog", "--no-input"));
        Assert.Contains("Kept orvano.json", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("orvano plan", _cli.Out, StringComparison.Ordinal);
        Assert.Equal("{ \"version\": 1 }\n", Read("orvano.json"));
        Assert.Empty(_cli.Api.To(HttpMethod.Get, "/v1/auth/sign_in_methods"));

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--project", "blog", "--force", "--no-input", "--json"));
        Assert.Equal("replaced", Actions(_cli.OutJson)["orvano.json"]);
        Assert.NotEqual("{ \"version\": 1 }\n", Read("orvano.json"));
    }

    [Fact]
    public async Task A_dry_run_creates_and_writes_nothing()
    {
        Person();

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--new-project", "blog", "--template", "flutter", "--agent", "--editor", "copilot", "--dry-run", "--no-input", "--json"));

        Assert.Empty(Creates);
        Assert.False(Directory.Exists(App));
        var result = _cli.OutJson;
        Assert.True(result["dry_run"]!.GetValue<bool>());
        Assert.Null(result["project"]!["id"]);
        Assert.False(result["project"]!["created"]!.GetValue<bool>());
        Assert.Null(result["config"]);
        var config = result["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == "orvano.json")!;
        Assert.Equal("create", config["action"]!.GetValue<string>());
        Assert.Equal("the new project's setup", config["note"]!.GetValue<string>());
        Assert.Equal("create", Actions(result)[".vscode/mcp.json"]);
        Assert.Equal("create", Actions(result)["lib/orvano_options.dart"]);
        Assert.Equal(["copilot", "agents"], result["skills"]!["agents"]!.AsArray().Select(a => a!.GetValue<string>()));

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--new-project", "blog", "--dry-run", "--no-input"));
        Assert.EndsWith("Dry run: nothing was created or written.\n", _cli.Out.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Contains("Would create the project blog", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_skill_the_installer_cannot_write_ends_init_after_its_files()
    {
        // Spec 0079, AC-18: the installer's error ends init after the files already written, which the report lists.
        Person((TestCli.ProjectId, "blog"));
        Directory.CreateDirectory(Path.Combine(App, ".claude", "skills", "orvano-email", "SKILL.md"));

        Assert.Equal(1, await _cli.RunAsync("init", "app", "--project", "blog", "--agent", "--editor", "claude", "--no-input", "--json"));

        Assert.Equal("cli.write_failed", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains(".claude/skills/orvano-email/SKILL.md", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("created", Actions(_cli.OutJson)["AGENTS.md"]);
        Assert.True(File.Exists(Path.Combine(App, ".mcp.json")));
        Assert.True(File.Exists(Path.Combine(App, ".claude", "skills", "orvano-quickstart", "SKILL.md")));
    }

    [Fact]
    public async Task A_dry_run_still_stops_at_a_conflict()
    {
        Person();
        Directory.CreateDirectory(App);
        File.WriteAllText(Path.Combine(App, "pubspec.yaml"), "name: mine\n");

        Assert.Equal(7, await _cli.RunAsync("init", "app", "--new-project", "blog", "--template", "dart", "--dry-run", "--no-input"));
        Assert.Empty(Creates);
    }

    [Fact]
    public async Task Without_a_login_or_a_project_init_says_what_is_missing()
    {
        _cli.Env["ORVANO_URL"] = TestCli.Url;
        Assert.Equal(3, await _cli.RunAsync("init", "app", "--no-input", "--json"));
        Assert.Equal("cli.not_signed_in", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());

        Person((TestCli.ProjectId, "blog"));
        Assert.Equal(2, await _cli.RunAsync("init", "app", "--no-input", "--json"));
        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.input_required", error["code"]!.GetValue<string>());
        Assert.Contains("--new-project", error["hint"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(App));
    }

    [Theory]
    [InlineData("--template", "rails")]
    [InlineData("--editor", "claude")]
    [InlineData("--mcp", "remote")]
    public async Task Flags_are_checked_before_any_call(string flag, string value)
    {
        Person();
        Assert.Equal(2, await _cli.RunAsync("init", "app", flag, value, "--new-project", "blog", "--no-input", "--json"));
        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task Other_flag_mistakes_are_usage_errors()
    {
        Person();
        Assert.Equal(2, await _cli.RunAsync("init", "app", "--agent", "--editor", "claude,vim", "--new-project", "blog", "--no-input"));
        Assert.Equal(2, await _cli.RunAsync("init", "app", "--agent", "--mcp", "cloud", "--new-project", "blog", "--no-input"));
        Assert.Equal(2, await _cli.RunAsync("init", "app", "--project", "blog", "--new-project", "blog", "--no-input"));
        File.WriteAllText(Path.Combine(_cli.Work, "notes.txt"), "x");
        Assert.Equal(2, await _cli.RunAsync("init", "notes.txt", "--new-project", "blog", "--no-input"));
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task An_agent_token_links_its_own_project_and_cannot_create_one()
    {
        _cli.SignInAgent();
        EmptyProject();

        Assert.Equal(4, await _cli.RunAsync("init", "app", "--new-project", "x", "--no-input", "--json"));
        Assert.Equal("cli.agent_token_not_allowed", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());

        Assert.Equal(2, await _cli.RunAsync("init", "app", "--project", OtherId, "--no-input", "--json"));
        Assert.Equal("cli.project_mismatch", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--no-input", "--json"));
        Assert.Equal(TestCli.ProjectId, JsonNode.Parse(Read(".orvano/link.json"))!["project_id"]!.GetValue<string>());
        Assert.Empty(Creates);
    }

    [Fact]
    public async Task The_picker_creates_a_project_and_asks_again_for_a_refused_name()
    {
        _cli.SignIn();
        _cli.Terminal = true;
        _cli.Input = "2\ntaken\napp\n";
        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200", 200, Answers.Projects((OtherId, "shop")));
        _cli.Api.On(HttpMethod.Post, "/v1/projects", _ => Problem(409, "project.name_taken", "A project named taken already exists."), _ => Json(201, Created));
        EmptyProject();

        Assert.Equal(0, await _cli.RunAsync("init", "app"));

        Assert.Equal(["taken", "app"], Creates.Select(c => c.Json!["name"]!.GetValue<string>()));
        Assert.Contains("Create a new project", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("A project named taken already exists.", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("Created the project blog", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_taken_name_with_new_project_is_a_conflict()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200", 200, Answers.Projects());
        _cli.Api.On(HttpMethod.Post, "/v1/projects", _ => Problem(409, "project.name_taken", "A project named blog already exists."));

        Assert.Equal(7, await _cli.RunAsync("init", "app", "--new-project", "blog", "--no-input", "--json"));
        Assert.Equal("project.name_taken", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(App, ".orvano", "link.json")));
    }

    [Fact]
    public async Task A_new_project_reuses_the_one_the_link_names()
    {
        Person((TestCli.ProjectId, "blog"));
        Directory.CreateDirectory(Path.Combine(App, ".orvano"));
        File.WriteAllText(Path.Combine(App, ".orvano", "link.json"),
            new JsonObject { ["version"] = 1, ["url"] = TestCli.Url, ["project_id"] = TestCli.ProjectId, ["project_name"] = "blog" }.ToJsonString());

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--new-project", "blog", "--no-input", "--json"));

        Assert.Empty(Creates);
        Assert.False(_cli.OutJson["project"]!["created"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_link_inside_the_folder_stops_the_run_before_any_write()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Person((TestCli.ProjectId, "blog"));
        var outside = Path.Combine(_cli.Home, "outside");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(App);
        Directory.CreateSymbolicLink(Path.Combine(App, "lib"), outside);

        Assert.Equal(6, await _cli.RunAsync("init", "app", "--project", "blog", "--template", "dart", "--no-input", "--json"));

        Assert.Equal("cli.unsafe_path", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
        Assert.False(File.Exists(Path.Combine(App, ".orvano", "link.json")));
    }

    [Fact]
    public async Task A_template_file_that_is_a_link_is_replaced_with_force_never_followed()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Person((TestCli.ProjectId, "blog"));
        var outside = Path.Combine(_cli.Home, "target.yaml");
        File.WriteAllText(outside, "keep me\n");
        Directory.CreateDirectory(App);
        File.CreateSymbolicLink(Path.Combine(App, "analysis_options.yaml"), outside);

        Assert.Equal(7, await _cli.RunAsync("init", "app", "--project", "blog", "--template", "dart", "--no-input"));
        Assert.Equal(0, await _cli.RunAsync("init", "app", "--project", "blog", "--template", "dart", "--force", "--no-input"));

        Assert.Equal("keep me\n", File.ReadAllText(outside));
        Assert.Null(new FileInfo(Path.Combine(App, "analysis_options.yaml")).LinkTarget);
    }

    [Fact]
    public async Task Remote_mcp_entries_point_at_the_instance()
    {
        Person((TestCli.ProjectId, "blog"));

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--project", "blog", "--agent", "--editor", "claude", "--editor", "codex,gemini", "--mcp", "remote", "--no-input", "--json"));

        Assert.Equal(["claude", "codex", "gemini"], _cli.OutJson["editors"]!.AsArray().Select(e => e!.GetValue<string>()));
        Assert.Equal($"{TestCli.Url}/mcp", JsonNode.Parse(Read(".mcp.json"))!["mcpServers"]!["orvano"]!["url"]!.GetValue<string>());
        Assert.Equal("http", JsonNode.Parse(Read(".mcp.json"))!["mcpServers"]!["orvano"]!["type"]!.GetValue<string>());
        Assert.Equal($"[mcp_servers.orvano]\nurl = \"{TestCli.Url}/mcp\"\n", Read(".codex/config.toml"));
        var gemini = JsonNode.Parse(Read(".gemini/settings.json"))!;
        Assert.Equal($"{TestCli.Url}/mcp", gemini["mcpServers"]!["orvano"]!["httpUrl"]!.GetValue<string>());
        Assert.Equal("""["AGENTS.md","GEMINI.md"]""", gemini["context"]!["fileName"]!.ToJsonString());
        Assert.DoesNotContain(_cli.OutJson["notices"]!.AsArray(), n => n!.GetValue<string>().Contains("PATH", StringComparison.Ordinal));
    }

    [Fact]
    public async Task No_editor_found_still_writes_agents_md()
    {
        Person((TestCli.ProjectId, "blog"));

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--project", "blog", "--agent", "--no-input", "--json"));

        Assert.Empty(_cli.OutJson["editors"]!.AsArray());
        Assert.Equal("created", Actions(_cli.OutJson)["AGENTS.md"]);
        Assert.Contains(_cli.OutJson["notices"]!.AsArray(), n => n!.GetValue<string>().StartsWith("No editor found", StringComparison.Ordinal));
        Assert.DoesNotContain("### Stack", Read("AGENTS.md"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Detected_editors_and_the_path_notice()
    {
        Person((TestCli.ProjectId, "blog"));
        Directory.CreateDirectory(Path.Combine(App, ".cursor"));
        _cli.Env["PATH"] = _cli.Home;

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--project", "blog", "--agent", "--no-input", "--json"));

        Assert.Equal(["cursor"], _cli.OutJson["editors"]!.AsArray().Select(e => e!.GetValue<string>()));
        Assert.Equal("created", Actions(_cli.OutJson)[".cursor/mcp.json"]);
        Assert.Contains(_cli.OutJson["notices"]!.AsArray(), n => n!.GetValue<string>().Contains("not on your PATH", StringComparison.Ordinal));

        if (!OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(_cli.Home, "orvano"), "");
            Assert.Equal(0, await _cli.RunAsync("init", "app", "--project", "blog", "--agent", "--no-input", "--json"));
            Assert.DoesNotContain(_cli.OutJson["notices"]!.AsArray(), n => n!.GetValue<string>().Contains("not on your PATH", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_folder_inside_another_project_gets_a_notice()
    {
        Person((TestCli.ProjectId, "blog"));
        File.WriteAllText(Path.Combine(_cli.Work, "orvano.json"), "{ \"version\": 1 }\n");

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--project", "blog", "--no-input"));

        Assert.Contains("is already an Orvano project folder", _cli.Out, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(App, "orvano.json")));
    }

    [Fact]
    public async Task Text_output_lists_each_file_and_the_next_steps()
    {
        Person((TestCli.ProjectId, "blog"));

        Assert.Equal(0, await _cli.RunAsync("init", "app", "--project", "blog", "--template", "dart", "--no-input"));

        var lines = _cli.Out.ReplaceLineEndings("\n").Split('\n');
        Assert.Contains("Created .orvano/link.json", lines);
        Assert.Contains("Created orvano.json", lines);
        Assert.Contains("Created bin/main.dart", lines);
        var next = Array.IndexOf(lines, "Next:");
        Assert.True(next > 0);
        Assert.Equal("  dart pub get", lines[next + 1]);
    }
}
