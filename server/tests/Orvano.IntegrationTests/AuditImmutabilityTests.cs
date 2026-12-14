using Npgsql;
using static Orvano.IntegrationTests.AuditTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The audit log is append only (spec 0014, AC-1, AC-2, AC-15): the app login may only insert and read; every login,
/// the owner included, is refused an update, a truncate and a delete without the trim gate; no row younger than 90 days
/// ever leaves; a diff has exactly <c>before</c> and <c>after</c>; the indexes exist (seven, plus spec 0080's agent index).
/// </summary>
public sealed class AuditImmutabilityTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string AppendOnly = "23001";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_app_login_holds_exactly_select_and_insert_and_is_refused_every_change()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var host = await new OrvanoAppFactory(owner).StartAsync(Cancel);
        var app = AppLoginOf(host, owner);
        var logins = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Orvano.Infrastructure.Database.DatabaseLogins>(host.Services);
        await PlantAsync(owner, "thing.made");
        var before = await SnapshotAsync(owner);

        Assert.Equal(["INSERT", "SELECT"], await ColumnAsync(owner, """
            SELECT privilege_type FROM information_schema.role_table_grants
            WHERE grantee = $1 AND table_schema = 'core' AND table_name = 'audit_events' ORDER BY 1
            """, Cancel, logins.AppUser));
        foreach (var sql in new[] { "UPDATE core.audit_events SET action = 'x.y'", "DELETE FROM core.audit_events", "TRUNCATE core.audit_events" })
        {
            await AssertPostgresErrorAsync(PostgresErrorCodes.InsufficientPrivilege, () => ExecuteAsync(app, sql, Cancel));
        }

        Assert.Equal(1L, await ScalarAsync<long>(app, "SELECT count(*) FROM core.audit_events WHERE action = 'thing.made'", Cancel));
        Assert.Equal(before, await SnapshotAsync(owner));
    }

    [Theory]
    [InlineData("UPDATE core.audit_events SET action = 'x.y'")]
    [InlineData("UPDATE core.audit_events SET occurred_at = occurred_at - interval '200 days'")]
    [InlineData("DELETE FROM core.audit_events")]
    [InlineData("TRUNCATE core.audit_events")]
    [InlineData("TRUNCATE core.audit_events CASCADE")]
    public async Task The_owner_is_refused_every_change_and_the_rows_stay(string sql)
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var host = await new OrvanoAppFactory(owner).StartAsync(Cancel);
        await PlantAsync(owner, "thing.made");
        await PlantAsync(owner, "thing.old", at: DateTimeOffset.UtcNow.AddDays(-200));
        var before = await SnapshotAsync(owner);

        var error = await AssertPostgresErrorAsync(AppendOnly, () => ExecuteAsync(owner, sql, Cancel));
        Assert.Equal("core.audit_events is append only", error.MessageText);
        Assert.Equal(before, await SnapshotAsync(owner));
    }

    [Fact]
    public async Task With_the_gate_set_by_hand_the_owner_removes_a_row_older_than_90_days_and_never_a_younger_one()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var host = await new OrvanoAppFactory(owner).StartAsync(Cancel);
        var fresh = await PlantAsync(owner, "thing.fresh", at: DateTimeOffset.UtcNow.AddDays(-89));
        var old = await PlantAsync(owner, "thing.old", at: DateTimeOffset.UtcNow.AddDays(-100));

        await AssertPostgresErrorAsync(AppendOnly, () => DeleteWithGateAsync(owner, fresh));
        await DeleteWithGateAsync(owner, old);

        Assert.Equal(["thing.fresh"], await ColumnAsync(owner, "SELECT action FROM core.audit_events WHERE action LIKE 'thing.%'", Cancel));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"before": null}""")]
    [InlineData("""{"after": {}}""")]
    [InlineData("""{"before": null, "after": null, "x": 1}""")]
    [InlineData("""{"before": 1, "after": "x"}""")]
    [InlineData("""{"before": [], "after": null}""")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    public async Task A_diff_without_exactly_before_and_after_as_objects_or_null_is_refused(string diff)
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var host = await new OrvanoAppFactory(owner).StartAsync(Cancel);
        var error = await AssertPostgresErrorAsync(PostgresErrorCodes.CheckViolation, () => PlantAsync(owner, "thing.made", diff: diff));
        Assert.Equal("ck_audit_events_diff", error.ConstraintName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"before": null, "after": null}""")]
    [InlineData("""{"before": {"name": "a"}, "after": {"name": "b"}}""")]
    [InlineData("""{"before": {"role": "admin"}, "after": null}""")]
    public async Task A_null_diff_and_the_right_shape_pass(string? diff)
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var host = await new OrvanoAppFactory(owner).StartAsync(Cancel);
        await PlantAsync(owner, "thing.made", diff: diff);
    }

    [Fact]
    public async Task The_indexes_and_the_guard_triggers_exist_after_startup()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var host = await new OrvanoAppFactory(owner).StartAsync(Cancel);

        Assert.Equal(
            [
                "ix_audit_events_action_occurred_at_id", "ix_audit_events_actor_id_occurred_at_id", "ix_audit_events_actor_type_occurred_at_id", "ix_audit_events_agent_project",
                "ix_audit_events_occurred_at_id", "ix_audit_events_project_id_occurred_at_id", "ix_audit_events_request_id", "ix_audit_events_target_occurred_at_id",
            ],
            await ColumnAsync(owner, "SELECT indexname FROM pg_indexes WHERE schemaname = 'core' AND tablename = 'audit_events' AND indexname LIKE 'ix_%' ORDER BY 1", Cancel));
        Assert.Contains("COLLATE \"C\"", await ScalarAsync<string>(owner, "SELECT indexdef FROM pg_indexes WHERE indexname = 'ix_audit_events_action_occurred_at_id'", Cancel), StringComparison.Ordinal);
        Assert.Contains("occurred_at DESC, id DESC", await ScalarAsync<string>(owner, "SELECT indexdef FROM pg_indexes WHERE indexname = 'ix_audit_events_occurred_at_id'", Cancel), StringComparison.Ordinal);
        var agentIndex = await ScalarAsync<string>(owner, "SELECT indexdef FROM pg_indexes WHERE indexname = 'ix_audit_events_agent_project'", Cancel);
        Assert.Contains("(project_id, occurred_at DESC, id DESC) WHERE (actor_type = 'agent'::text)", agentIndex, StringComparison.Ordinal);
        Assert.Equal(
            ["audit_events_guard_delete", "audit_events_no_truncate", "audit_events_no_update"],
            await ColumnAsync(owner, "SELECT tgname FROM pg_trigger WHERE tgrelid = 'core.audit_events'::regclass AND NOT tgisinternal ORDER BY 1", Cancel));
    }

    private static async Task DeleteWithGateAsync(string owner, Guid id)
    {
        await using var connection = new NpgsqlConnection(owner);
        await connection.OpenAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        await using (var gate = new NpgsqlCommand("SELECT set_config('orvano.audit_trim', 'on', true)", connection, transaction))
        {
            await gate.ExecuteNonQueryAsync(Cancel);
        }

        await using (var delete = new NpgsqlCommand("DELETE FROM core.audit_events WHERE id = $1", connection, transaction))
        {
            delete.Parameters.Add(new NpgsqlParameter { Value = id });
            await delete.ExecuteNonQueryAsync(Cancel);
        }

        await transaction.CommitAsync(Cancel);
    }

    private static async Task<List<string>> SnapshotAsync(string owner) =>
        await ColumnAsync(owner, "SELECT id::text || '|' || action || '|' || occurred_at::text FROM core.audit_events ORDER BY id", Cancel);
}
