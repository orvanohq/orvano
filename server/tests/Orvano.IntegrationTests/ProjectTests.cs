using System.Net;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Create, list and get a project (spec 0012, AC-1, AC-2, AC-14).</summary>
public sealed class ProjectEndpointsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_developer_creates_a_project_with_its_schema_roles_event_and_audit_row()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        using var response = await client.SendAsync(Request(HttpMethod.Post, "/v1/projects", admin, new { name = "  Store  " }), Cancel);
        var body = await JsonAsync(response, HttpStatusCode.Created, Cancel);
        var id = body.GetProperty("id").GetString()!;
        var suffix = id[4..];

        Assert.Equal($"/v1/projects/{id}", response.Headers.Location?.OriginalString);
        Assert.Equal("Store", body.GetProperty("name").GetString());
        Assert.Equal(body.GetProperty("created_at").GetString(), body.GetProperty("updated_at").GetString());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_namespace WHERE nspname = $1", Cancel, "prj_" + suffix));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_roles WHERE rolname IN ($1, $2)", Cancel, $"prj_{suffix}_owner", $"prj_{suffix}_api"));
        Assert.Equal([admin.AccountId], await ColumnAsync(owner, "SELECT core.typeid('acc', actor_id) FROM core.outbox_events WHERE type = 'project.created'", Cancel));
        Assert.Equal(["Store"], await ColumnAsync(owner, "SELECT diff->'after'->>'name' FROM core.audit_events WHERE action = 'project.created'", Cancel));
    }

    [Fact]
    public async Task A_bad_or_taken_name_is_refused_and_creates_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var blank = await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Post, "/v1/projects", admin, new { name = "   " }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("too_short", blank.GetProperty("errors")[0].GetProperty("code").GetString());
        var tooLong = await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Post, "/v1/projects", admin, new { name = new string('a', 64) }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("too_long", tooLong.GetProperty("errors")[0].GetProperty("code").GetString());
        var control = await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Post, "/v1/projects", admin, new { name = "a\u0007b" }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("invalid_format", control.GetProperty("errors")[0].GetProperty("code").GetString());
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Post, "/v1/projects", admin, new { name = "STORE" }), Cancel), HttpStatusCode.Conflict, "project.name_taken");

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.projects", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_namespace WHERE nspname LIKE 'prj\\_%'", Cancel));
    }

    [Fact]
    public async Task Any_member_lists_newest_first_in_pages_and_gets_one_and_an_unknown_id_is_not_found()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var first = await client.CreateProjectIdAsync(admin, "One", Cancel);
        var second = await client.CreateProjectIdAsync(admin, "Two", Cancel);
        var third = await client.CreateProjectIdAsync(admin, "Three", Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);

        var page = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/projects?limit=2", viewer), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal([third, second], page.GetProperty("data").EnumerateArray().Select(p => p.GetProperty("id").GetString()!));
        var cursor = page.GetProperty("next_cursor").GetString()!;
        var rest = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, $"/v1/projects?limit=2&cursor={Uri.EscapeDataString(cursor)}", viewer), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal([first], rest.GetProperty("data").EnumerateArray().Select(p => p.GetProperty("id").GetString()!));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, rest.GetProperty("next_cursor").ValueKind);

        var one = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, $"/v1/projects/{second}", viewer), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("Two", one.GetProperty("name").GetString());
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/projects/prj_01jf8k2m4q0000000000000000", viewer), Cancel), HttpStatusCode.NotFound, "project.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Post, "/v1/projects", viewer, new { name = "Nope" }), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
    }

    [Fact]
    public async Task A_dry_run_create_answers_the_body_and_the_event_and_leaves_no_row_role_or_schema()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        using var request = Request(HttpMethod.Post, "/v1/projects", admin, new { name = "Ghost" });
        request.Headers.Add("Orvano-Dry-Run", "true");
        var body = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal("Ghost", body.GetProperty("result").GetProperty("name").GetString());
        Assert.Equal(201, body.GetProperty("status").GetInt32());
        Assert.Contains(body.GetProperty("effects").GetProperty("events").EnumerateArray(), e => e.GetProperty("type").GetString() == "project.created");
        var suffix = body.GetProperty("result").GetProperty("id").GetString()![4..];
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.projects", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_namespace WHERE nspname = $1", Cancel, "prj_" + suffix));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_roles WHERE rolname IN ($1, $2)", Cancel, $"prj_{suffix}_owner", $"prj_{suffix}_api"));
    }

    [Fact]
    public async Task The_same_idempotency_key_twice_creates_one_project()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        string? firstId = null;
        for (var i = 0; i < 2; i++)
        {
            using var request = Request(HttpMethod.Post, "/v1/projects", admin, new { name = "Once" });
            request.Headers.Add("Idempotency-Key", "create-once");
            var body = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.Created, Cancel);
            firstId ??= body.GetProperty("id").GetString();
            Assert.Equal(firstId, body.GetProperty("id").GetString());
        }

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.projects", Cancel));
    }
}

/// <summary>The <c>Orvano-Project</c> header on a marked endpoint (spec 0012, AC-8).</summary>
public sealed class ProjectResolutionTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_header_sets_the_project_and_a_walled_read_sees_only_its_rows()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var a = await client.CreateProjectIdAsync(admin, "A", Cancel);
        var b = await client.CreateProjectIdAsync(admin, "B", Cancel);
        await client.CreatePlatformAsync(admin, a, "web", "https://a.example.com", Cancel);
        await client.CreatePlatformAsync(admin, b, "web", "https://b.example.com", Cancel);

        var list = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/platforms", admin, a), Cancel), HttpStatusCode.OK, Cancel);

        Assert.Equal(["https://a.example.com"], list.GetProperty("data").EnumerateArray().Select(p => p.GetProperty("identifier").GetString()!));
    }

    [Fact]
    public async Task A_missing_malformed_wrong_kind_or_unknown_project_is_refused_with_its_code()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/platforms", admin, null), Cancel), HttpStatusCode.BadRequest, "project.required");
        var invalid = await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(InProject(HttpMethod.Get, "/v1/platforms", admin, "nope")), Cancel), HttpStatusCode.BadRequest, "id.invalid");
        Assert.Contains("Orvano-Project", invalid.GetProperty("detail").GetString(), StringComparison.Ordinal);
        var wrong = await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(InProject(HttpMethod.Get, "/v1/platforms", admin, "mem_01jf8k2m4q0000000000000000")), Cancel), HttpStatusCode.BadRequest, "id.wrong_type");
        Assert.Contains("Orvano-Project", wrong.GetProperty("detail").GetString(), StringComparison.Ordinal);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/platforms", admin, "prj_01jf8k2m4q0000000000000000"), Cancel), HttpStatusCode.NotFound, "project.not_found");
    }

    [Fact]
    public async Task A_caller_with_no_session_gets_auth_required_for_any_project_and_no_lookup_happens()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var real = await client.CreateProjectIdAsync(admin, "Real", Cancel);

        using var unknown = new HttpRequestMessage(HttpMethod.Get, "/v1/platforms");
        unknown.Headers.Add(ProjectHeader, "prj_01jf8k2m4q0000000000000000");
        await ApiTestHost.ProblemAsync(await client.SendAsync(unknown, Cancel), HttpStatusCode.Unauthorized, "auth.required");
        using var known = new HttpRequestMessage(HttpMethod.Get, "/v1/platforms");
        known.Headers.Add(ProjectHeader, real);
        await ApiTestHost.ProblemAsync(await client.SendAsync(known, Cancel), HttpStatusCode.Unauthorized, "auth.required");
    }

    [Fact]
    public async Task A_caller_with_no_organization_finds_no_project_even_a_real_one()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var real = await client.CreateProjectIdAsync(admin, "Real", Cancel);
        await client.CreatePlatformAsync(admin, real, "web", "https://a.example.com", Cancel);

        // The test Identify stage sets a caller with a role but no organization, so the header alone never picks a project.
        using var request = ApiTestHost.Request(HttpMethod.Get, "/v1/platforms", actor: ApiTestHost.NewAccount(), role: "viewer");
        request.Headers.Add(ProjectHeader, real);
        await ApiTestHost.ProblemAsync(await client.SendAsync(request, Cancel), HttpStatusCode.NotFound, "project.not_found");
    }

    [Fact]
    public async Task An_endpoint_without_the_mark_ignores_a_bad_header()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        using var request = Request(HttpMethod.Get, "/v1/projects", admin);
        request.Headers.Add(ProjectHeader, "nope");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request, Cancel)).StatusCode);
    }
}

/// <summary>Registering and listing platforms (spec 0012, AC-9, AC-10).</summary>
public sealed class PlatformEndpointsTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_developer_registers_a_web_origin_in_normal_form_with_its_event_and_audit_row()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        using var response = await client.SendAsync(InProject(HttpMethod.Post, "/v1/platforms", admin, project, new { type = "web", name = " Web ", identifier = "HTTPS://App.Example.com:443/" }), Cancel);
        var body = await JsonAsync(response, HttpStatusCode.Created, Cancel);
        var id = body.GetProperty("id").GetString()!;

        Assert.Equal($"/v1/platforms/{id}", response.Headers.Location?.OriginalString);
        Assert.Equal("https://app.example.com", body.GetProperty("identifier").GetString());
        Assert.Equal("Web", body.GetProperty("name").GetString());
        Assert.Equal(project, body.GetProperty("project_id").GetString());
        Assert.Equal(["https://app.example.com"], await ColumnAsync(owner, "SELECT payload->>'identifier' FROM core.outbox_events WHERE type = 'platform.created'", Cancel));
        Assert.Equal(["web"], await ColumnAsync(owner, "SELECT diff->'after'->>'type' FROM core.audit_events WHERE action = 'platform.created'", Cancel));
    }

    [Fact]
    public async Task Duplicates_ignoring_case_are_refused_but_the_same_origin_on_two_projects_is_fine()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var a = await client.CreateProjectIdAsync(admin, "A", Cancel);
        var b = await client.CreateProjectIdAsync(admin, "B", Cancel);

        await client.CreatePlatformAsync(admin, a, "ios", "com.Example.App", Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/platforms", admin, a, new { type = "ios", name = "Again", identifier = "com.example.app" }), Cancel), HttpStatusCode.Conflict, "platform.identifier_taken");
        await client.CreatePlatformAsync(admin, a, "android", "com.example.app", Cancel);
        await client.CreatePlatformAsync(admin, b, "ios", "com.example.app", Cancel);
    }

    [Fact]
    public async Task Get_update_and_delete_work_with_their_events_and_audit_rows()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var id = (await client.CreatePlatformAsync(admin, project, "web", "https://a.example.com", Cancel, name: "Web")).GetProperty("id").GetString()!;

        var one = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/platforms/{id}", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("Web", one.GetProperty("name").GetString());

        var changed = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/platforms/{id}", admin, project, new { identifier = "http://localhost:5173" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("http://localhost:5173", changed.GetProperty("identifier").GetString());
        Assert.Equal("web", changed.GetProperty("type").GetString());
        Assert.Equal(["http://localhost:5173"], await ColumnAsync(owner, "SELECT payload->>'identifier' FROM core.outbox_events WHERE type = 'platform.updated'", Cancel));
        Assert.Equal(["https://a.example.com>http://localhost:5173:name=false"],
            await ColumnAsync(owner, "SELECT (diff->'before'->>'identifier') || '>' || (diff->'after'->>'identifier') || ':name=' || (diff->'after' ? 'name')::text FROM core.audit_events WHERE action = 'platform.updated'", Cancel));

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/platforms/{id}", admin, project, new { name = "Web" }), Cancel)).StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'platform.updated'", Cancel));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/platforms/{id}", admin, project), Cancel)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.platforms", Cancel));
        Assert.Equal(["http://localhost:5173"], await ColumnAsync(owner, "SELECT payload->>'identifier' FROM core.outbox_events WHERE type = 'platform.deleted'", Cancel));
        Assert.Equal(["Web"], await ColumnAsync(owner, "SELECT diff->'before'->>'name' FROM core.audit_events WHERE action = 'platform.deleted'", Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/platforms/{id}", admin, project), Cancel), HttpStatusCode.NotFound, "platform.not_found");
    }

    [Fact]
    public async Task Two_changes_of_one_platform_at_once_take_turns_and_a_delete_records_what_it_removed()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Acme", Cancel);
        var id = (await client.CreatePlatformAsync(admin, project, "web", "https://old.example.com", Cancel, "Old")).GetProperty("id").GetString()!;
        HttpRequestMessage Change(HttpMethod method, object? body = null) => InProject(method, $"/v1/platforms/{id}", admin, project, body);

        // Sends both while the row is held, the second only once the first waits, so both started before either could write.
        async Task<HttpResponseMessage[]> AtOnceAsync(HttpRequestMessage first, HttpRequestMessage second)
        {
            await using var holder = new Npgsql.NpgsqlConnection(owner);
            await holder.OpenAsync(Cancel);
            await using var held = await holder.BeginTransactionAsync(Cancel);
            await using (var take = new Npgsql.NpgsqlCommand("SELECT id FROM projects.platforms FOR UPDATE", holder, held))
            {
                await take.ExecuteNonQueryAsync(Cancel);
            }

            Task Waiting(long count) => PipelineTestHost.WaitUntilAsync(
                async () => await ScalarAsync<long>(postgres.SuperuserFor(owner),
                    "SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND datname = current_database() AND query LIKE '%projects.platforms%'", Cancel) == count,
                TimeSpan.FromSeconds(10), $"{count} changes to wait on the platform");
            var one = client.SendAsync(first, Cancel);
            await Waiting(1);
            var two = client.SendAsync(second, Cancel);
            await Waiting(2);
            await held.CommitAsync(Cancel);
            return await Task.WhenAll(one, two);
        }

        var renamed = await AtOnceAsync(Change(HttpMethod.Patch, new { name = "New" }), Change(HttpMethod.Patch, new { identifier = "https://new.example.com" }));
        Assert.Equal("https://old.example.com", (await JsonAsync(renamed[0], HttpStatusCode.OK, Cancel)).GetProperty("identifier").GetString());
        var second = await JsonAsync(renamed[1], HttpStatusCode.OK, Cancel);
        Assert.Equal(("New", "https://new.example.com"), (second.GetProperty("name").GetString(), second.GetProperty("identifier").GetString()));
        Assert.Equal(["New https://old.example.com", "New https://new.example.com"], await ColumnAsync(owner,
            "SELECT (payload->>'name') || ' ' || (payload->>'identifier') FROM core.outbox_events WHERE type = 'platform.updated' ORDER BY seq", Cancel));

        var removed = await AtOnceAsync(Change(HttpMethod.Patch, new { identifier = "https://last.example.com" }), Change(HttpMethod.Delete));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.NoContent], removed.Select(r => r.StatusCode));
        Assert.Equal(["https://last.example.com"], await ColumnAsync(owner, "SELECT payload->>'identifier' FROM core.outbox_events WHERE type = 'platform.deleted'", Cancel));
        Assert.Equal(["https://last.example.com"], await ColumnAsync(owner, "SELECT diff->'before'->>'identifier' FROM core.audit_events WHERE action = 'platform.deleted'", Cancel));
    }

    [Fact]
    public async Task A_platform_of_one_project_is_not_found_under_another_projects_header()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var a = await client.CreateProjectIdAsync(admin, "A", Cancel);
        var b = await client.CreateProjectIdAsync(admin, "B", Cancel);
        var id = (await client.CreatePlatformAsync(admin, a, "web", "https://a.example.com", Cancel)).GetProperty("id").GetString()!;

        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, $"/v1/platforms/{id}", admin, b), Cancel), HttpStatusCode.NotFound, "platform.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Patch, $"/v1/platforms/{id}", admin, b, new { name = "X" }), Cancel), HttpStatusCode.NotFound, "platform.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/platforms/{id}", admin, b), Cancel), HttpStatusCode.NotFound, "platform.not_found");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.platforms", Cancel));
    }

    [Fact]
    public async Task The_limit_holds_with_two_creates_at_once()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Projects:MaxPlatformsPerProject"] = "2" });
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.CreatePlatformAsync(admin, project, "web", "https://a.example.com", Cancel);

        var first = client.SendAsync(InProject(HttpMethod.Post, "/v1/platforms", admin, project, new { type = "web", name = "B", identifier = "https://b.example.com" }), Cancel);
        var second = client.SendAsync(InProject(HttpMethod.Post, "/v1/platforms", admin, project, new { type = "web", name = "C", identifier = "https://c.example.com" }), Cancel);
        var statuses = (await Task.WhenAll(first, second)).Select(r => r.StatusCode).Order().ToList();

        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], statuses);
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.platforms", Cancel));
        var limit = await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/platforms", admin, project, new { type = "ios", name = "D", identifier = "com.example.d" }), Cancel), HttpStatusCode.Conflict, "platform.limit_reached");
        Assert.Contains("2 platforms", limit.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_viewer_reads_but_changes_nothing()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(InProject(HttpMethod.Get, "/v1/platforms", viewer, project), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/platforms", viewer, project, new { type = "web", name = "W", identifier = "https://a.example.com" }), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
    }

    [Fact]
    public async Task A_bad_identifier_states_the_rule_of_its_type()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/platforms", admin, project, new { type = "web", name = "Web", identifier = "https://*.example.com" }), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        var error = problem.GetProperty("errors")[0];
        Assert.Equal("identifier", error.GetProperty("field").GetString());
        Assert.Contains("http:// or https://", error.GetProperty("detail").GetString(), StringComparison.Ordinal);
    }
}

/// <summary>Renaming a project (spec 0012, AC-3).</summary>
public sealed class ProjectRenameTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_rename_writes_its_event_and_audit_row_and_the_same_name_writes_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var created = await client.CreateProjectAsync(admin, "Store", Cancel);
        var id = created.GetProperty("id").GetString()!;
        await Task.Delay(5, Cancel);

        var renamed = await JsonAsync(await client.SendAsync(Request(HttpMethod.Patch, $"/v1/projects/{id}", admin, new { name = " Shop " }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("Shop", renamed.GetProperty("name").GetString());
        Assert.NotEqual(created.GetProperty("updated_at").GetString(), renamed.GetProperty("updated_at").GetString());
        Assert.Equal(["Store>Shop"], await ColumnAsync(owner, "SELECT (payload->>'previous_name') || '>' || (payload->>'name') FROM core.outbox_events WHERE type = 'project.renamed'", Cancel));
        Assert.Equal(["Store>Shop"], await ColumnAsync(owner, "SELECT (diff->'before'->>'name') || '>' || (diff->'after'->>'name') FROM core.audit_events WHERE action = 'project.renamed'", Cancel));

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Patch, $"/v1/projects/{id}", admin, new { name = "Shop" }), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Request(HttpMethod.Patch, $"/v1/projects/{id}", admin, new { }), Cancel)).StatusCode);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'project.renamed'", Cancel));

        // A name that differs only by case is a change.
        await JsonAsync(await client.SendAsync(Request(HttpMethod.Patch, $"/v1/projects/{id}", admin, new { name = "SHOP" }), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'project.renamed'", Cancel));
    }

    [Fact]
    public async Task A_taken_name_a_null_name_and_an_unknown_project_are_refused()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var id = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.CreateProjectIdAsync(admin, "Shop", Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Patch, $"/v1/projects/{id}", admin, new { name = "shop" }), Cancel), HttpStatusCode.Conflict, "project.name_taken");
        var missing = await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(Request(HttpMethod.Patch, $"/v1/projects/{id}", admin, new { name = (string?)null })), Cancel), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("required", missing.GetProperty("errors")[0].GetProperty("code").GetString());
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Patch, "/v1/projects/prj_01jf8k2m4q0000000000000000", admin, new { name = "X" }), Cancel), HttpStatusCode.NotFound, "project.not_found");
    }

    [Fact]
    public async Task Two_renames_at_once_each_record_the_right_previous_name()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var id = await client.CreateProjectIdAsync(admin, "Zero", Cancel);

        var first = client.SendAsync(Request(HttpMethod.Patch, $"/v1/projects/{id}", admin, new { name = "One" }), Cancel);
        var second = client.SendAsync(Request(HttpMethod.Patch, $"/v1/projects/{id}", admin, new { name = "Two" }), Cancel);
        await Task.WhenAll(first, second);

        var pairs = await ColumnAsync(owner, "SELECT (payload->>'previous_name') || '>' || (payload->>'name') FROM core.outbox_events WHERE type = 'project.renamed' ORDER BY id", Cancel);
        Assert.Equal(2, pairs.Count);
        Assert.Equal("Zero", pairs[0].Split('>')[0]);
        Assert.Equal(pairs[0].Split('>')[1], pairs[1].Split('>')[0]);
    }
}

/// <summary>Deleting a project (spec 0012, AC-4, AC-5, AC-14).</summary>
public sealed class ProjectDeleteTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_delete_removes_the_row_platforms_schema_roles_and_data_key_and_frees_the_name()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var id = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        await client.CreatePlatformAsync(admin, id, "web", "https://a.example.com", Cancel);
        await client.CreatePlatformAsync(admin, other, "web", "https://b.example.com", Cancel);
        await ExecuteAsync(owner, $"CREATE TABLE \"{id}\".items (id int)", Cancel);
        await host.ProtectAsync(Orvano.Infrastructure.Secrets.SecretScope.ForProject(Orvano.Wire.Ids.ProjectId.Parse(id, null)), "value");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.data_keys WHERE core.typeid('prj', project_id) = $1", Cancel, id));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{id}", admin), Cancel)).StatusCode);

        Assert.Equal(["Other"], await ColumnAsync(owner, "SELECT name FROM projects.projects", Cancel));
        Assert.Equal(["https://b.example.com"], await ColumnAsync(owner, "SELECT identifier FROM projects.platforms", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_namespace WHERE nspname = $1", Cancel, id));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_roles WHERE rolname IN ($1, $2)", Cancel, id + "_owner", id + "_api"));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.data_keys WHERE core.typeid('prj', project_id) = $1", Cancel, id));
        Assert.Equal(["Store"], await ColumnAsync(owner, "SELECT payload->>'name' FROM core.outbox_events WHERE type = 'project.deleted'", Cancel));
        Assert.Equal(["1"], await ColumnAsync(owner, "SELECT diff->'before'->>'platforms' FROM core.audit_events WHERE action = 'project.deleted'", Cancel));

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{id}", admin), Cancel), HttpStatusCode.NotFound, "project.not_found");
        await client.CreateProjectIdAsync(admin, "Store", Cancel);
    }

    [Fact]
    public async Task A_failure_after_the_schema_drop_leaves_everything()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var id = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.CreatePlatformAsync(admin, id, "web", "https://a.example.com", Cancel);
        await ExecuteAsync(owner, $"CREATE TABLE \"{id}\".items (id int)", Cancel);

        // A row that points at the project makes the row delete fail, after the schema and the roles are gone.
        await ExecuteAsync(owner, "CREATE SCHEMA scratch", Cancel);
        await ExecuteAsync(owner, "CREATE TABLE scratch.refs (project_id uuid REFERENCES projects.projects (id))", Cancel);
        await ExecuteAsync(owner, $"INSERT INTO scratch.refs SELECT id FROM projects.projects", Cancel);

        var response = await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{id}", admin), Cancel);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.projects", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.platforms", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM \"{id}\".items", Cancel));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_roles WHERE rolname IN ($1, $2)", Cancel, id + "_owner", id + "_api"));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'project.deleted'", Cancel));
    }

    [Fact]
    public async Task A_held_lock_gives_busy_and_a_dry_run_neither_waits_nor_changes_anything()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Projects:DeleteLockTimeout"] = "00:00:01" });
        await using var _h = host;
        using var client = host.Client();
        var id = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.CreatePlatformAsync(admin, id, "web", "https://a.example.com", Cancel);
        await ExecuteAsync(owner, $"CREATE TABLE \"{id}\".items (id int)", Cancel);

        await using var holder = new Npgsql.NpgsqlConnection(owner);
        await holder.OpenAsync(Cancel);
        await using var held = await holder.BeginTransactionAsync(Cancel);
        await using (var lockTable = new Npgsql.NpgsqlCommand($"LOCK TABLE \"{id}\".items IN ACCESS SHARE MODE", holder, held))
        {
            await lockTable.ExecuteNonQueryAsync(Cancel);
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{id}", admin), Cancel), HttpStatusCode.Conflict, "project.busy");

        using var dry = Request(HttpMethod.Delete, $"/v1/projects/{id}", admin);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var body = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"The dry run waited {watch.Elapsed}.");
        Assert.Equal(204, body.GetProperty("status").GetInt32());
        Assert.Contains(body.GetProperty("effects").GetProperty("events").EnumerateArray(), e => e.GetProperty("type").GetString() == "project.deleted");

        await held.RollbackAsync(Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.projects", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.platforms", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_namespace WHERE nspname = $1", Cancel, id));
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_roles WHERE rolname IN ($1, $2)", Cancel, id + "_owner", id + "_api"));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'project.deleted'", Cancel));
    }

    [Fact]
    public async Task A_delete_succeeds_after_the_api_role_was_granted_something_outside_its_schema()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var id = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await ExecuteAsync(owner, "CREATE SCHEMA scratch", Cancel);
        await ExecuteAsync(owner, "CREATE TABLE scratch.shared (id int)", Cancel);
        await ExecuteAsync(owner, $"GRANT USAGE ON SCHEMA scratch TO \"{id}_api\"", Cancel);
        await ExecuteAsync(owner, $"GRANT SELECT ON scratch.shared TO \"{id}_api\"", Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{id}", admin), Cancel)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_roles WHERE rolname IN ($1, $2)", Cancel, id + "_owner", id + "_api"));
    }

    [Fact]
    public async Task Only_an_admin_deletes()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var id = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{id}", developer), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.projects", Cancel));
    }
}
