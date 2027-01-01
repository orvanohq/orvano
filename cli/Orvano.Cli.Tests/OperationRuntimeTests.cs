using Orvano.Cli.Tests.Support;
using static Orvano.Cli.Tests.Support.FakeApi;

namespace Orvano.Cli.Tests;

/// <summary>The generated commands' runtime (spec 0070, AC-5 to AC-14), through real generated commands.</summary>
public sealed class OperationRuntimeTests : IDisposable
{
    private const string Project = """{"id":"prj_01jf0000000000000000000000","organization_id":"org_01jf0000000000000000000000","name":"blog","created_at":"2026-12-08T12:00:00Z","updated_at":"2026-12-08T12:00:00Z"}""";

    private const string Key = """
        {"id":"key_01jf0000000000000000000000","name":"ci","kind":"secret","scopes":["storage.read"],"prefix":"ork_live","status":"live",
         "token":"ork_live_supersecretvalue","created_at":"2026-12-08T12:00:00Z","expires_at":null}
        """;

    private const string Pending = """{"pending_approval":{"id":"apr_01jf0000000000000000000000","status":"pending","expires_at":"2026-12-09T12:00:00Z"}}""";

    private readonly TestCli _cli = new();

    public void Dispose() => _cli.Dispose();

    // ---- AC-5, AC-7, AC-13: the request and the output ------------------------------------------------------------

    [Fact]
    public async Task A_list_sends_its_path_with_no_project_and_prints_a_table()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Get, "/v1/projects", 200, $$"""{"data":[{{Project}}],"next_cursor":null}""");

        Assert.Equal(0, await _cli.RunAsync("projects", "list"));
        var sent = _cli.Api.Requests.Single();
        Assert.Null(sent.Header("Orvano-Project"));
        var lines = _cli.Out.TrimEnd().Split('\n');
        Assert.Equal("ID\tORGANIZATION ID\tNAME\tCREATED AT\tUPDATED AT", lines[0]);
        Assert.Equal("prj_01jf0000000000000000000000\torg_01jf0000000000000000000000\tblog\t2026-12-08T12:00:00Z\t2026-12-08T12:00:00Z", lines[1]);
    }

    [Fact]
    public async Task Json_prints_the_server_answer_unchanged_and_an_empty_page_says_so()
    {
        _cli.SignIn();
        var page = $$"""{"data":[{{Project}}],"next_cursor":null}""";
        _cli.Api.On(HttpMethod.Get, "/v1/projects", _ => Json(200, page), _ => Json(200, """{"data":[],"next_cursor":null}"""));

        Assert.Equal(0, await _cli.RunAsync("projects", "list", "--json"));
        Assert.Equal(page, _cli.Out.Trim());
        Assert.Equal(0, await _cli.RunAsync("projects", "list"));
        Assert.Equal("Nothing here yet.", _cli.Out.Trim());
    }

    [Fact]
    public async Task An_object_prints_lines_with_one_level_of_nesting()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/storage/buckets/avatars", 200, """
            {"id":"bkt_01jf0000000000000000000000","name":"avatars","max_file_size":1048576,"allowed_mime_types":["image/png","image/jpeg"],"public":false,
             "rules":{"read":["users"],"create":[]},"created_at":"2026-12-08T12:00:00Z","updated_at":"2026-12-08T12:00:00Z","note":null,"deep":{"a":{"b":1}},"files":[{"x":1},{"x":2}]}
            """);

        Assert.Equal(0, await _cli.RunAsync("storage", "buckets", "get", "avatars"));
        Assert.Equal(TestCli.ProjectId, _cli.Api.Requests[^1].Header("Orvano-Project"));
        Assert.Contains("name: avatars\n", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("allowed_mime_types: image/png, image/jpeg\n", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("public: no\n", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("rules.read: users\n", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("rules.create: -\n", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("note: -\n", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("deep.a: {\"b\":1}\n", _cli.Out, StringComparison.Ordinal);
        Assert.Contains("files: 2 items\n", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Arguments_are_escaped_into_the_path()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/storage/buckets/a%2F..%2Fb", 200, "{}");

        Assert.Equal(0, await _cli.RunAsync("storage", "buckets", "get", "a/../b"));
        Assert.Equal("/v1/storage/buckets/a%2F..%2Fb", _cli.Api.Requests[^1].Path);
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    public async Task An_argument_that_is_no_part_of_a_path_is_refused_and_sends_nothing(string value)
    {
        _cli.SignIn();
        _cli.Link();

        Assert.Equal(2, await _cli.RunAsync("users", "end-session", "usr_01jf0000000000000000000000", value, "--yes", "--json"));
        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Equal(2, await _cli.RunAsync("storage", "buckets", "get", value, "--json"));
        Assert.DoesNotContain(_cli.Api.Requests, r => r.Path.StartsWith("/v1/auth/", StringComparison.Ordinal) || r.Path.StartsWith("/v1/storage/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("--project")]
    [InlineData("ORVANO_PROJECT")]
    [InlineData("link.json")]
    public async Task A_project_that_is_not_printable_ascii_is_refused_and_sends_nothing(string source)
    {
        const string Value = TestCli.ProjectId + "\r\nX-Other: 1";
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Get, "/v1/storage/buckets/avatars", 200, "{}");
        string[] args = ["storage", "buckets", "get", "avatars", "--json"];
        switch (source)
        {
            case "--project":
                args = [.. args, "--project", Value];
                break;
            case "ORVANO_PROJECT":
                _cli.Env["ORVANO_PROJECT"] = Value;
                break;
            default:
                _cli.Link(projectId: Value);
                break;
        }

        Assert.Equal(2, await _cli.RunAsync(args));
        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Contains("Orvano-Project", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task An_integer_argument_must_be_a_whole_number()
    {
        _cli.SignIn();
        Assert.Equal(2, await _cli.RunAsync("github", "repositories", "list", "twelve", "--json"));
        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);

        _cli.Api.On(HttpMethod.Get, "/v1/github/installations/12/repositories", 200, """{"data":[],"next_cursor":null}""");
        Assert.Equal(0, await _cli.RunAsync("github", "repositories", "list", "12"));
    }

    [Fact]
    public async Task Data_and_flags_build_the_body_and_flags_win()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/storage/buckets", 201, """{"id":"bkt_01jf0000000000000000000000","name":"avatars"}""");
        File.WriteAllText(Path.Combine(_cli.Work, "rules.json"), """{"read":["users"]}""");

        var code = await _cli.RunAsync("storage", "buckets", "create", "--data", """{"name":"old","public":true,"extra":[1,2]}""", "--name", "avatars",
            "--max-file-size", "1048576", "--allowed-mime-types", "image/png", "--allowed-mime-types", "image/jpeg", "--no-public", "--rules", "@rules.json");
        Assert.True(code == 0, _cli.Error);
        var body = _cli.Api.Requests[^1].Json!;
        Assert.Equal("avatars", body["name"]!.GetValue<string>());
        Assert.Equal(1048576, body["max_file_size"]!.GetValue<long>());
        Assert.Equal(["image/png", "image/jpeg"], body["allowed_mime_types"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.False(body["public"]!.GetValue<bool>());
        Assert.Equal("users", body["rules"]!["read"]![0]!.GetValue<string>());
        Assert.Equal(2, body["extra"]!.AsArray().Count);
        Assert.Equal("application/json; charset=utf-8", _cli.Api.Requests[^1].Header("Content-Type"));
        Assert.Equal("key-1", _cli.Api.Requests[^1].Header("Idempotency-Key"));
    }

    [Fact]
    public async Task A_body_with_nothing_given_is_an_empty_object()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Patch, "/v1/storage/buckets/avatars", 200, "{}");

        Assert.Equal(0, await _cli.RunAsync("storage", "buckets", "update", "avatars"));
        Assert.Equal("{}", _cli.Api.Requests[^1].Body);
    }

    [Theory]
    [InlineData("[1,2]", 6, "cli.input_invalid")]
    [InlineData("{not json", 6, "cli.input_invalid")]
    public async Task Data_must_be_a_json_object(string data, int exit, string code)
    {
        _cli.SignIn();
        _cli.Link();
        Assert.Equal(exit, await _cli.RunAsync("storage", "buckets", "create", "--data", data, "--json"));
        Assert.Equal(code, _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task A_json_flag_and_an_enum_flag_are_checked_locally()
    {
        _cli.SignIn();
        _cli.Link();
        Assert.Equal(2, await _cli.RunAsync("storage", "buckets", "create", "--name", "a", "--rules", "{broken", "--json"));
        Assert.Contains("--rules", _cli.ErrorJson["error"]!["detail"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(2, await _cli.RunAsync("keys", "create", "--name", "ci", "--scopes", "storage.everything", "--json"));
        Assert.Equal(2, await _cli.RunAsync("storage", "buckets", "update", "avatars", "--public", "--no-public", "--json"));
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task Data_from_standard_input()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Input = """{"name":"avatars"}""";
        _cli.Api.On(HttpMethod.Post, "/v1/storage/buckets", 201, "{}");

        Assert.Equal(0, await _cli.RunAsync("storage", "buckets", "create", "--data", "-"));
        Assert.Equal("avatars", _cli.Api.Requests[^1].Json!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_docs_sample_body_is_sent_as_it_is()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Orvano.slnx")))
        {
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("No repo root above the test folder.");
        }

        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/storage/buckets", 201, """{"id":"bkt_01jf0000000000000000000000","name":"avatars"}""");
        var sample = Path.Combine(root, "website", "samples", "cli", "bodies", "bucket.json");

        Assert.Equal(0, await _cli.RunAsync("storage", "buckets", "create", "--data", "@" + sample, "--max-file-size", "1048576"));
        var body = _cli.Api.Requests[^1].Json!.AsObject();
        Assert.Equal(["name", "max_file_size", "allowed_mime_types", "public", "rules"], body.Select(p => p.Key));
        Assert.Equal("avatars", body["name"]!.GetValue<string>());
        Assert.Equal(1048576, body["max_file_size"]!.GetValue<long>());
        Assert.Equal(["read", "create", "update", "delete"], body["rules"]!.AsObject().Select(p => p.Key));
    }

    // ---- AC-6: secret fields --------------------------------------------------------------------------------------

    [Fact]
    public async Task A_secret_comes_from_a_file_with_one_newline_trimmed_and_is_never_printed()
    {
        _cli.SignIn();
        File.WriteAllText(Path.Combine(_cli.Work, "smtp-password"), "hunter2-secret\r\n");
        _cli.Api.On(HttpMethod.Patch, "/v1/email/smtp", 200, """{"host":"smtp.example.com","port":587,"has_password":true}""");

        Assert.Equal(0, await _cli.RunAsync("email", "smtp", "update", "--host", "smtp.example.com", "--port", "587", "--password-file", "smtp-password"));
        Assert.Equal("hunter2-secret", _cli.Api.Requests[^1].Json!["password"]!.GetValue<string>());
        Assert.DoesNotContain("hunter2", _cli.Out + _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_secret_on_the_command_line_is_refused_and_not_echoed()
    {
        _cli.SignIn();
        Assert.Equal(6, await _cli.RunAsync("email", "smtp", "update", "--data", """{"password":"hunter2-secret"}""", "--json"));
        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.input_invalid", error["code"]!.GetValue<string>());
        Assert.Equal("Pass password from a file: --password-file <path>", error["hint"]!.GetValue<string>());
        Assert.DoesNotContain("hunter2", _cli.Out + _cli.Error, StringComparison.Ordinal);
        Assert.Empty(_cli.Api.Requests);

        Assert.Equal(2, await _cli.RunAsync("email", "smtp", "update", "--password", "hunter2-secret"));
        Assert.Empty(_cli.Api.Requests);
    }

    [Fact]
    public async Task A_secret_may_be_cleared_inline_and_may_come_from_a_data_file()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Patch, "/v1/oauth_providers/google", 200, "{}");
        var cleared = await _cli.RunAsync("auth", "providers", "update", "google", "--data", """{"client_secret":null}""");
        Assert.True(cleared == 0, _cli.Error);
        Assert.Null(_cli.Api.Requests[^1].Json!["client_secret"]);

        File.WriteAllText(Path.Combine(_cli.Work, "google.json"), """{"client_secret":"from-a-file"}""");
        Assert.Equal(0, await _cli.RunAsync("auth", "providers", "update", "google", "--data", "@google.json"));
        Assert.Equal("from-a-file", _cli.Api.Requests[^1].Json!["client_secret"]!.GetValue<string>());
    }

    [Fact]
    public async Task Standard_input_is_read_once()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Input = "secret";
        Assert.Equal(2, await _cli.RunAsync("auth", "providers", "update", "google", "--client-secret-file", "-", "--apple-private-key-file", "-", "--json"));
        Assert.Equal("cli.usage", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);
    }

    // ---- AC-7: project and credential -----------------------------------------------------------------------------

    [Fact]
    public async Task A_project_operation_needs_a_project_and_the_server_decides_access()
    {
        _cli.SignIn();
        Assert.Equal(2, await _cli.RunAsync("keys", "list", "--json"));
        Assert.Equal("cli.not_linked", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());

        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/api_keys", _ => Problem(403, "auth.role_required", "Only an admin may do this."));
        Assert.Equal(4, await _cli.RunAsync("keys", "list", "--json"));
        Assert.Equal("auth.role_required", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_agent_token_acts_only_in_its_own_project()
    {
        _cli.SignInAgent();
        Assert.Equal(2, await _cli.RunAsync("keys", "list", "--project", "prj_01jf9999999999999999999999", "--json"));
        Assert.Equal("cli.project_mismatch", _cli.ErrorJson["error"]!["code"]!.GetValue<string>());
    }

    // ---- AC-8: retries and keys -----------------------------------------------------------------------------------

    [Fact]
    public async Task A_change_with_a_key_reuses_it_on_retry_and_one_without_is_sent_once()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/storage/buckets", _ => Problem(503, "platform.unavailable"), _ => Json(201, "{}"));
        Assert.Equal(0, await _cli.RunAsync("storage", "buckets", "create", "--name", "a"));
        var sent = _cli.Api.To(HttpMethod.Post, "/v1/storage/buckets");
        Assert.Equal(2, sent.Count);
        Assert.Equal(sent[0].Header("Idempotency-Key"), sent[1].Header("Idempotency-Key"));

        _cli.Api.On(HttpMethod.Post, "/v1/db/default/sql", _ => Problem(503, "platform.unavailable"));
        Assert.Equal(9, await _cli.RunAsync("db", "sql", "default", "--sql", "select 1"));
        var sql = _cli.Api.To(HttpMethod.Post, "/v1/db/default/sql").Single();
        Assert.Null(sql.Header("Idempotency-Key"));
    }

    // ---- AC-9: dry run --------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_dry_run_sends_the_header_asks_nothing_and_prints_the_envelope()
    {
        _cli.SignIn();
        _cli.Link();
        var envelope = """{"dry_run":true,"status":204,"result":null}""";
        _cli.Api.On(HttpMethod.Delete, "/v1/storage/buckets/avatars", 200, envelope);

        Assert.Equal(0, await _cli.RunAsync("storage", "buckets", "delete", "avatars", "--dry-run", "--json"));
        Assert.Equal(envelope, _cli.Out.Trim());
        Assert.Equal("true", _cli.Api.Requests[^1].Header("Orvano-Dry-Run"));

        Assert.Equal(0, await _cli.RunAsync("storage", "buckets", "delete", "avatars", "--dry-run"));
        Assert.Equal("Dry run: nothing changed. The server would answer 204.", _cli.Out.Trim());
    }

    [Fact]
    public async Task A_dry_run_with_a_result_prints_it_and_a_read_ignores_the_flag()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Post, "/v1/projects", 200, """{"dry_run":true,"status":201,"result":{"id":"prj_new","name":"shop"}}""");
        Assert.Equal(0, await _cli.RunAsync("projects", "create", "--name", "shop", "--dry-run"));
        Assert.Equal("Dry run: nothing changed.\nid: prj_new\nname: shop", _cli.Out.Trim());

        _cli.Api.On(HttpMethod.Get, "/v1/projects", 200, """{"data":[],"next_cursor":null}""");
        Assert.Equal(0, await _cli.RunAsync("projects", "list", "--dry-run"));
        Assert.Null(_cli.Api.Requests[^1].Header("Orvano-Dry-Run"));
    }

    // ---- AC-10: paging ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task All_walks_every_page_and_a_page_points_at_the_next()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200", 200, """{"data":[{"id":"prj_a","name":"a"}],"next_cursor":"c1"}""");
        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200&cursor=c1", 200, """{"data":[{"id":"prj_b","name":"b"}],"next_cursor":"c2"}""");
        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=200&cursor=c2", 200, """{"data":[{"id":"prj_c","name":"ć"}],"next_cursor":null}""");

        Assert.Equal(0, await _cli.RunAsync("projects", "list", "--all", "--json"));
        Assert.Equal("""{"data":[{"id":"prj_a","name":"a"},{"id":"prj_b","name":"b"},{"id":"prj_c","name":"ć"}],"next_cursor":null}""", _cli.Out.Trim());

        _cli.Api.On(HttpMethod.Get, "/v1/projects?limit=1", 200, """{"data":[{"id":"prj_a","name":"a"}],"next_cursor":"c1"}""");
        Assert.Equal(0, await _cli.RunAsync("projects", "list", "--limit", "1"));
        Assert.Contains("More results: run it again with --cursor c1, or with --all.", _cli.Error, StringComparison.Ordinal);

        Assert.Equal(2, await _cli.RunAsync("projects", "list", "--all", "--cursor", "c1"));
        Assert.Equal(2, await _cli.RunAsync("projects", "list", "--limit", "500"));
    }

    // ---- AC-11: confirmation ----------------------------------------------------------------------------------------

    [Fact]
    public async Task A_delete_needs_yes_when_nobody_can_answer()
    {
        _cli.SignIn();
        _cli.Link();
        Assert.Equal(8, await _cli.RunAsync("platforms", "delete", "plt_1", "--json"));
        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.confirmation_required", error["code"]!.GetValue<string>());
        Assert.Equal("Pass --yes to confirm.", error["hint"]!.GetValue<string>());
        Assert.Empty(_cli.Api.Requests);

        _cli.Api.On(HttpMethod.Delete, "/v1/platforms/plt_1", _ => Empty(204));
        Assert.Equal(0, await _cli.RunAsync("platforms", "delete", "plt_1", "--yes"));
        Assert.Equal("Done.", _cli.Out.Trim());
        Assert.Equal(0, await _cli.RunAsync("platforms", "delete", "plt_1", "--yes", "--json"));
        Assert.Equal("""{"status":204}""", _cli.Out.Trim());
    }

    [Fact]
    public async Task A_person_confirms_by_typing_the_name()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Terminal = true;
        _cli.Input = "plt_2\n";
        Assert.Equal(8, await _cli.RunAsync("platforms", "delete", "plt_1"));
        Assert.Contains("Type plt_1 to confirm:", _cli.Error, StringComparison.Ordinal);
        Assert.Empty(_cli.Api.Requests);

        _cli.Input = "plt_1\n";
        _cli.Api.On(HttpMethod.Delete, "/v1/platforms/plt_1", _ => Empty(204));
        Assert.Equal(0, await _cli.RunAsync("platforms", "delete", "plt_1"));
    }

    [Fact]
    public async Task A_command_with_no_argument_asks_for_its_command_word()
    {
        _cli.SignIn();
        _cli.Terminal = true;
        _cli.Input = "smtp\n";
        _cli.Api.On(HttpMethod.Delete, "/v1/email/smtp", _ => Empty(204));
        Assert.Equal(0, await _cli.RunAsync("email", "smtp", "delete"));
        Assert.Contains("Type smtp to confirm:", _cli.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_marked_change_confirms_too()
    {
        _cli.SignIn();
        _cli.Link();
        Assert.Equal(8, await _cli.RunAsync("keys", "roll", "key_1"));
        Assert.Empty(_cli.Api.Requests);
    }

    // ---- AC-13: what stands beside a list -----------------------------------------------------------------------------

    [Fact]
    public async Task What_an_answer_says_beside_its_list_prints_under_the_table()
    {
        _cli.SignIn();
        _cli.Api.On(HttpMethod.Get, "/v1/github/app/deliveries", 200, """{"data":[],"reachable":false,"last_delivery_at":null}""");
        Assert.Equal(0, await _cli.RunAsync("github", "app", "deliveries"));
        Assert.Equal("Nothing here yet.\nreachable: no\nlast_delivery_at: -\n", _cli.Out.ReplaceLineEndings("\n"));

        _cli.Link();
        _cli.Api.On(HttpMethod.Get, "/v1/skills", 200, """{"version":"1.2.3","data":[{"name":"orvano-email","description":"Email."}]}""");
        Assert.Equal(0, await _cli.RunAsync("skills", "list"));
        Assert.EndsWith("\nversion: 1.2.3\n", _cli.Out.ReplaceLineEndings("\n"), StringComparison.Ordinal);
    }

    // ---- AC-12: agent approvals -------------------------------------------------------------------------------------

    [Fact]
    public async Task An_agent_token_asks_for_an_approval_and_a_person_deletes()
    {
        _cli.SignInAgent();
        _cli.Api.On(HttpMethod.Post, "/v1/storage/buckets/avatars/request_delete", 200, Pending);
        Assert.Equal(10, await _cli.RunAsync("storage", "buckets", "delete", "avatars", "--reason", "Old uploads", "--json"));
        var error = _cli.ErrorJson["error"]!;
        Assert.Equal("cli.approval_pending", error["code"]!.GetValue<string>());
        Assert.Equal(10, _cli.ErrorJson["exit_code"]!.GetValue<int>());
        Assert.Equal("apr_01jf0000000000000000000000", error["approval"]!["id"]!.GetValue<string>());
        Assert.Equal("pending", error["approval"]!["status"]!.GetValue<string>());
        Assert.Equal("Old uploads", _cli.Api.To(HttpMethod.Post, "/v1/storage/buckets/avatars/request_delete").Single().Json!["reason"]!.GetValue<string>());
        Assert.Empty(_cli.Api.To(HttpMethod.Delete, "/v1/storage/buckets/avatars"));

        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Delete, "/v1/storage/buckets/avatars", _ => Empty(204));
        Assert.Equal(0, await _cli.RunAsync("storage", "buckets", "delete", "avatars", "--yes", "--reason", "ignored"));
        Assert.Single(_cli.Api.To(HttpMethod.Delete, "/v1/storage/buckets/avatars"));
    }

    [Fact]
    public async Task An_agent_dry_run_tries_the_request_and_a_long_reason_is_refused()
    {
        _cli.SignInAgent();
        _cli.Api.On(HttpMethod.Post, "/v1/storage/buckets/avatars/request_delete", 200, """{"dry_run":true,"status":200,"result":null}""");
        Assert.Equal(0, await _cli.RunAsync("storage", "buckets", "delete", "avatars", "--dry-run"));
        Assert.Equal("true", _cli.Api.Requests[^1].Header("Orvano-Dry-Run"));

        Assert.Equal(2, await _cli.RunAsync("storage", "buckets", "delete", "avatars", "--reason", new string('x', 501)));
    }

    // ---- AC-14: secret answers --------------------------------------------------------------------------------------

    [Fact]
    public async Task A_secret_answer_warns_a_person_in_text_only()
    {
        _cli.SignIn();
        _cli.Link();
        _cli.Api.On(HttpMethod.Post, "/v1/api_keys", 201, Key);

        Assert.Equal(0, await _cli.RunAsync("keys", "create", "--name", "ci", "--scopes", "storage.read"));
        Assert.Contains("This answer holds a secret you can see only now.", _cli.Error, StringComparison.Ordinal);
        Assert.Contains("token: ork_live_supersecretvalue", _cli.Out, StringComparison.Ordinal);
        Assert.Equal(["storage.read"], _cli.Api.Requests[^1].Json!["scopes"]!.AsArray().Select(n => n!.GetValue<string>()));

        Assert.Equal(0, await _cli.RunAsync("keys", "create", "--name", "ci", "--scopes", "storage.read", "--json"));
        Assert.Equal("", _cli.Error);
        Assert.Contains("ork_live_supersecretvalue", _cli.Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_agent_gets_no_warning_since_it_never_gets_the_secret()
    {
        _cli.SignInAgent();
        _cli.Api.On(HttpMethod.Post, "/v1/api_keys", 201, Key.Replace("\"ork_live_supersecretvalue\"", "null", StringComparison.Ordinal));
        Assert.Equal(0, await _cli.RunAsync("keys", "create", "--name", "ci", "--scopes", "storage.read"));
        Assert.DoesNotContain("secret you can see", _cli.Error, StringComparison.Ordinal);
    }
}
