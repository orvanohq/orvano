using System.Net;
using System.Text.Json;
using Npgsql;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuditTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// The list's filters (spec 0014, AC-4, AC-5, AC-14): each one narrows, several must all match, an action family
/// matches whole parts, the time bounds are inclusive and exclusive, bad filters are field errors collected in one
/// answer, a well formed filter that matches nothing is an empty page, and a slow query answers <c>503</c>.
/// </summary>
public sealed class AuditFilterTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Each_filter_narrows_the_list_and_several_must_all_match()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.Client();
        var (p1, p2) = (ProjectId.New(), ProjectId.New());
        var (account, key, agent, user) = (AccountId.New(), ApiKeyId.New(), AgentTokenId.New(), UserId.New());
        var (r1, r2) = (RequestId.New(), RequestId.New());

        var a = await PlantAsync(owner, "widget.created", "account", account.Value, "ada@example.com", "widget", "w1", p1.Value, r1.Value, T0);
        var b = await PlantAsync(owner, "widget.renamed", "api_key", key.Value, "Backend", "widget", "w2", p2.Value, r2.Value, T0.AddHours(1));
        var c = await PlantAsync(owner, "widget_x.created", "agent", agent.Value, "Claude", "gadget", "g1", null, null, T0.AddHours(2));
        var d = await PlantAsync(owner, "widget.part.made", "user", user.Value, "u@example.com", "widget", "w1", p1.Value, null, T0.AddHours(3));
        var e = await PlantAsync(owner, "api_key.created", "system", targetType: "api_key", at: T0.AddHours(4));
        var f = await PlantAsync(owner, "api_keyx.created", "system", targetType: "api_keyx", at: T0.AddHours(5));

        async Task<List<Guid>> IdsAsync(string query) =>
            [.. (await ListAsync(client, admin, query)).GetProperty("data").EnumerateArray().Select(i => AuditEventId.Parse(i.GetProperty("id").GetString()!, null).Value)];

        Assert.Equal([d, a], await IdsAsync($"project_id={p1}"));
        Assert.Equal([b], await IdsAsync("actor_type=api_key"));
        Assert.Equal([c], await IdsAsync("actor_type=agent"));
        Assert.Equal([a], await IdsAsync($"actor_id={account}"));
        Assert.Equal([d], await IdsAsync($"actor_type=user&actor_id={user}"));
        Assert.Equal([a], await IdsAsync("action=widget.created"));
        Assert.Equal([d, b, a], await IdsAsync("action=widget.*"));
        Assert.Equal([d], await IdsAsync("action=widget.part.*"));
        Assert.Equal([e], await IdsAsync("action=api_key.*"));
        Assert.Equal([f], await IdsAsync("action=api_keyx.*"));
        Assert.Equal([d, b, a], await IdsAsync("target_type=widget"));
        Assert.Equal([d, a], await IdsAsync("target_type=widget&target_id=w1"));
        Assert.Equal([c, b], await IdsAsync("occurred_from=2026-01-01T10:00:00Z&occurred_until=2026-01-01T12:00:00.000000Z"));
        Assert.Equal([b], await IdsAsync("occurred_from=2026-01-01T11:00:00%2B01:00&occurred_until=2026-01-01T11:00:00.000001%2B01:00"));
        Assert.Equal([b], await IdsAsync($"request_id={r2}"));
        Assert.Equal([d, a], await IdsAsync($"project_id={p1}&action=widget.*&target_type=widget&occurred_from=2026-01-01T09:00:00Z"));
        Assert.Equal([d], await IdsAsync($"project_id={p1}&action=widget.*&target_type=widget&actor_type=user"));

        // A filter that matches nothing is an empty page: a project nobody has, and an action no feature writes.
        Assert.Empty(await IdsAsync($"project_id={ProjectId.New()}"));
        Assert.Empty(await IdsAsync("action=nothing.happened"));
    }

    [Theory]
    [InlineData("action=Bad!", "action", "invalid_format")]
    [InlineData("action=api_key", "action", "invalid_format")]
    [InlineData("action=api_key.*.*", "action", "invalid_format")]
    [InlineData("action=*", "action", "invalid_format")]
    [InlineData("target_type=Widget", "target_type", "invalid_format")]
    [InlineData("project_id=prj_nope", "project_id", "invalid_format")]
    [InlineData("project_id=acc_01jf8k2m4q0000000000000000", "project_id", "invalid_value")]
    [InlineData("request_id=req_bad", "request_id", "invalid_format")]
    [InlineData("request_id=prj_01jf8k2m4q0000000000000000", "request_id", "invalid_value")]
    [InlineData("actor_type=robot", "actor_type", "invalid_value")]
    [InlineData("actor_id=nope", "actor_id", "invalid_format")]
    [InlineData("actor_id=prj_01jf8k2m4q0000000000000000", "actor_id", "invalid_value")]
    [InlineData("actor_type=api_key&actor_id=acc_01jf8k2m4q0000000000000000", "actor_id", "invalid_value")]
    [InlineData("actor_type=system&actor_id=acc_01jf8k2m4q0000000000000000", "actor_id", "invalid_value")]
    [InlineData("occurred_from=2026-01-01", "occurred_from", "invalid_format")]
    [InlineData("occurred_from=2026-01-01T00:00:00", "occurred_from", "invalid_format")]
    [InlineData("occurred_from=2026-01-01T00:00:00.1234567Z", "occurred_from", "invalid_format")]
    [InlineData("occurred_until=2026-01-01 00:00:00Z", "occurred_until", "invalid_format")]
    [InlineData("occurred_from=2026-01-01T00:00:00Z&occurred_until=2026-01-01T00:00:00Z", "occurred_until", "invalid_value")]
    [InlineData("occurred_from=2026-01-02T00:00:00Z&occurred_until=2026-01-01T00:00:00Z", "occurred_until", "invalid_value")]
    [InlineData("target_id=w1", "target_type", "required")]
    [InlineData("project_id=prj_01jf8k2m4q0000000000000000&project_id=prj_01jf8k2m4q0000000000000001", "project_id", "invalid")]
    [InlineData("action=a.b&action=a.c", "action", "invalid")]
    public async Task A_malformed_filter_is_a_field_error_never_an_id_error(string query, string field, string code)
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.Client();
        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/audit_events?" + query, admin), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
        Assert.Equal("query", error.GetProperty("in").GetString());
        Assert.Equal(field, error.GetProperty("field").GetString());
        Assert.Equal(code, error.GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_target_id_over_255_characters_is_too_long_and_three_bad_filters_give_three_errors()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.Client();

        var tooLong = await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, $"/v1/audit_events?target_type=widget&target_id={new string('w', 256)}", admin), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal("too_long", Assert.Single(tooLong.GetProperty("errors").EnumerateArray()).GetProperty("code").GetString());
        await ListAsync(client, admin, $"target_type=widget&target_id={new string('w', 255)}");

        var three = await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/audit_events?request_id=x&action=X&project_id=y", admin), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(["project_id", "action", "request_id"], three.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("field").GetString()).ToArray());
    }

    [Fact]
    public async Task A_cursor_only_works_with_the_filters_it_was_made_for()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.Client();
        var cursor = (await ListAsync(client, admin, "limit=1")).GetProperty("next_cursor").GetString();
        Assert.NotNull(cursor);
        await ListAsync(client, admin, $"limit=1&cursor={cursor}");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, $"/v1/audit_events?limit=1&action=instance.*&cursor={cursor}", admin), Cancel),
            HttpStatusCode.BadRequest, "pagination.cursor_invalid");
    }

    [Fact]
    public async Task A_query_the_database_stops_at_the_statement_timeout_answers_503_with_a_hint()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Audit:QueryTimeout"] = "00:00:01" });
        await using var _ = host;
        using var client = host.Client();

        await using var connection = new NpgsqlConnection(owner);
        await connection.OpenAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        await using (var lockTable = new NpgsqlCommand("LOCK TABLE core.audit_events IN ACCESS EXCLUSIVE MODE", connection, transaction))
        {
            await lockTable.ExecuteNonQueryAsync(Cancel);
        }

        var problem = await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/audit_events?action=project.*", admin), Cancel),
            HttpStatusCode.ServiceUnavailable, "audit_event.query_timeout");
        Assert.Contains("occurred_from", problem.GetProperty("hint").GetString(), StringComparison.Ordinal);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, $"/v1/audit_events/{AuditEventId.New()}", admin), Cancel),
            HttpStatusCode.ServiceUnavailable, "audit_event.query_timeout");
        await transaction.RollbackAsync(Cancel);

        var warning = Assert.Single(host.Logs.Entries, entry => entry.Level == Microsoft.Extensions.Logging.LogLevel.Warning && entry.Message.Contains("statement timeout", StringComparison.Ordinal)
            && entry.Message.Contains("action", StringComparison.Ordinal));
        Assert.DoesNotContain("project.*", warning.Message, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Array, (await ListAsync(client, admin, "limit=1")).GetProperty("data").ValueKind);
    }

    [Theory]
    [InlineData("Audit:QueryTimeout", "00:00:00")]
    [InlineData("Audit:QueryTimeout", "00:01:01")]
    [InlineData("Audit:Retention", "30.00:00:00")]
    [InlineData("Audit:Retention", "89.23:59:59")]
    public async Task A_setting_out_of_range_stops_startup_and_names_the_setting(string setting, string value)
    {
        await using var host = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string> { [setting] = value });
        var failure = host.StartupValidationFailure();
        Assert.NotNull(failure);
        Assert.Contains(setting, failure.Message, StringComparison.Ordinal);
    }
}
