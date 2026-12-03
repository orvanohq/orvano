using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuditTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// <c>GET /v1/audit_events</c> and <c>GET /v1/audit_events/{id}</c> (spec 0014, AC-3, AC-6 to AC-9): the order, every
/// field, a cursor walk while rows are written, the single read, who may read, the actor mapping, and rows that outlive
/// what they describe.
/// </summary>
public sealed class AuditListTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_admin_lists_every_change_newest_first_with_every_field()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await JsonAsync(await client.SendAsync(Request(HttpMethod.Patch, $"/v1/projects/{project}", admin, new { name = "Shop" }), Cancel), HttpStatusCode.OK, Cancel);
        var (key, _) = await client.CreateKeyAsync(admin, project, Cancel);

        var page = await ListAsync(client, admin, "limit=200");
        var items = page.GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(JsonValueKind.Null, page.GetProperty("next_cursor").ValueKind);
        Assert.Equal("api_key.created", items[0].GetProperty("action").GetString());
        Assert.Equal("project.renamed", items[1].GetProperty("action").GetString());
        Assert.Contains(items, i => i.GetProperty("action").GetString() == "project.created");
        Assert.Contains(items, i => i.GetProperty("action").GetString() == "instance.claimed");

        // Newest first: occurred_at, then id, both descending.
        for (var i = 1; i < items.Count; i++)
        {
            var newer = (items[i - 1].GetProperty("occurred_at").GetDateTimeOffset(), items[i - 1].GetProperty("id").GetString()!);
            var older = (items[i].GetProperty("occurred_at").GetDateTimeOffset(), items[i].GetProperty("id").GetString()!);
            Assert.True(newer.Item1 > older.Item1 || (newer.Item1 == older.Item1 && string.CompareOrdinal(newer.Item2, older.Item2) > 0), $"Row {i} is out of order.");
        }

        var created = items[0];
        Assert.StartsWith("aud_", created.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.Equal("account", created.GetProperty("actor").GetProperty("type").GetString());
        Assert.Equal(admin.AccountId, created.GetProperty("actor").GetProperty("id").GetString());
        Assert.Equal(Name, created.GetProperty("actor").GetProperty("name").GetString());
        Assert.Equal("api_key", created.GetProperty("target").GetProperty("type").GetString());
        Assert.Equal(key.GetProperty("id").GetString(), created.GetProperty("target").GetProperty("id").GetString());
        Assert.StartsWith("org_", created.GetProperty("organization_id").GetString(), StringComparison.Ordinal);
        Assert.Equal(project, created.GetProperty("project_id").GetString());
        Assert.Equal(JsonValueKind.Null, created.GetProperty("diff").GetProperty("before").ValueKind);
        Assert.Equal("Backend", created.GetProperty("diff").GetProperty("after").GetProperty("name").GetString());
        Assert.True(created.TryGetProperty("ip", out var ip) && ip.ValueKind is System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.String);
        Assert.StartsWith("req_", created.GetProperty("request_id").GetString(), StringComparison.Ordinal);

        // The address reads with no mask suffix (host(ip)); the in memory test server gives a session request none.
        var planted = await PlantAsync(owner, "thing.made");
        await ExecuteAsync(owner, "ALTER TABLE core.audit_events DISABLE TRIGGER audit_events_no_update", Cancel);
        await ExecuteAsync(owner, "UPDATE core.audit_events SET ip = '10.1.2.3/24' WHERE id = $1", Cancel, planted);
        await ExecuteAsync(owner, "ALTER TABLE core.audit_events ENABLE TRIGGER audit_events_no_update", Cancel);
        var withIp = (await ListAsync(client, admin, "action=thing.made")).GetProperty("data")[0];
        Assert.Equal("10.1.2.3", withIp.GetProperty("ip").GetString());

        var renamed = items[1].GetProperty("diff");
        Assert.Equal("Store", renamed.GetProperty("before").GetProperty("name").GetString());
        Assert.Equal("Shop", renamed.GetProperty("after").GetProperty("name").GetString());
    }

    [Fact]
    public async Task A_cursor_walk_returns_every_row_of_the_first_call_exactly_once_while_rows_are_written()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.Client();
        for (var i = 0; i < 3; i++)
        {
            await client.CreateProjectIdAsync(admin, $"Project {i}", Cancel);
        }

        var before = (await ListAsync(client, admin, "limit=200")).GetProperty("data").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToList();
        Assert.True(before.Count > 4);

        var seen = new List<string>();
        string? cursor = null;
        var round = 0;
        do
        {
            var page = await ListAsync(client, admin, cursor is null ? "limit=2" : $"limit=2&cursor={cursor}");
            seen.AddRange(page.GetProperty("data").EnumerateArray().Select(i => i.GetProperty("id").GetString()!));
            cursor = page.GetProperty("next_cursor").GetString();

            // Another change commits between pages: it is newer than the walk, so it never shows up in it.
            await client.CreateProjectIdAsync(admin, $"Later {round++}", Cancel);
        }
        while (cursor is not null);

        Assert.Equal(seen.Count, seen.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(before, seen);
    }

    [Fact]
    public async Task The_single_read_answers_the_list_item_and_refuses_unknown_malformed_and_wrong_kind_ids()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.Client();
        var first = (await ListAsync(client, admin, "limit=1")).GetProperty("data")[0];
        var id = first.GetProperty("id").GetString()!;

        var one = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, $"/v1/audit_events/{id}", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(first.GetRawText(), one.GetRawText());

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, $"/v1/audit_events/{AuditEventId.New()}", admin), Cancel), HttpStatusCode.NotFound, "audit_event.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(Request(HttpMethod.Get, "/v1/audit_events/aud_nope", admin)), Cancel), HttpStatusCode.BadRequest, "id.invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(ContractCheck.Skip(Request(HttpMethod.Get, $"/v1/audit_events/{ProjectId.New()}", admin)), Cancel), HttpStatusCode.BadRequest, "id.wrong_type");
    }

    [Fact]
    public async Task Only_admins_read_the_log_and_reading_it_writes_nothing()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.Client();
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel, email: "ada@orvano.example.com");
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, secret) = await client.CreateKeyAsync(admin, project, Cancel);
        await host.Relay().RelayOnceAsync(Cancel);

        var audits = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events", Cancel);
        var events = await ScalarAsync<long>(owner, "SELECT (SELECT count(*) FROM core.outbox_events) + (SELECT count(*) FROM core.events)", Cancel);

        foreach (var path in new[] { "/v1/audit_events", $"/v1/audit_events/{AuditEventId.New()}" })
        {
            await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, path, developer), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
            await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, path, viewer), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
            await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, path, null), Cancel), HttpStatusCode.Unauthorized, "auth.required");
            await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, path, secret), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        }

        await ListAsync(client, admin, "limit=200");
        await ListAsync(client, admin, "limit=1&action=project.*");

        Assert.Equal(audits, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT (SELECT count(*) FROM core.outbox_events) + (SELECT count(*) FROM core.events)", Cancel));
    }

    [Fact]
    public async Task Anonymous_and_system_rows_read_with_no_id_or_name_and_a_key_row_with_its_prefixed_id_and_name()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.Client();
        await ApiTestHost.ProblemAsync(await client.PostAsJsonAsync("/v1/account/sessions", new { email = Email, password = "wrong password" }, Cancel),
            HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        var keyId = ApiKeyId.New();
        await PlantAsync(owner, "api_key.renamed", actorType: "api_key", actorId: keyId.Value, actorName: "Backend", targetType: "api_key", targetId: keyId.ToString());

        var anonymous = (await ListAsync(client, admin, "actor_type=anonymous")).GetProperty("data")[0].GetProperty("actor");
        Assert.Equal("""{"type":"anonymous","id":null,"name":null}""", anonymous.GetRawText());

        var system = (await ListAsync(client, admin, "actor_type=system&action=organization.created")).GetProperty("data")[0].GetProperty("actor");
        Assert.Equal("""{"type":"system","id":null,"name":null}""", system.GetRawText());

        var key = (await ListAsync(client, admin, $"actor_id={keyId}")).GetProperty("data")[0].GetProperty("actor");
        Assert.Equal($$"""{"type":"api_key","id":"{{keyId}}","name":"Backend"}""", key.GetRawText());
    }

    [Fact]
    public async Task Rows_outlive_a_deleted_project_and_a_removed_member()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.Client();
        var (member, grace) = await host.JoinAsync(admin, "developer", Cancel);
        var project = await client.CreateProjectIdAsync(grace, "Store", Cancel);
        var graceRows = (await ListAsync(client, admin, $"actor_id={grace.AccountId}")).GetProperty("data").GetArrayLength();
        Assert.True(graceRows > 0);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/members/{member}", admin), Cancel)).StatusCode);
        await host.RunRemovalPipelineAsync(Cancel);

        var actions = (await ListAsync(client, admin, $"project_id={project}")).GetProperty("data").EnumerateArray().Select(i => i.GetProperty("action").GetString()).ToList();
        Assert.Contains("project.created", actions);
        Assert.Contains("project.deleted", actions);

        var rows = (await ListAsync(client, admin, $"actor_id={grace.AccountId}")).GetProperty("data").EnumerateArray().ToList();
        Assert.True(rows.Count >= graceRows);
        Assert.All(rows, r => Assert.Equal("Grace Hopper", r.GetProperty("actor").GetProperty("name").GetString()));
    }
}
