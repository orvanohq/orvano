using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Who may touch the pipeline (spec 0008, AC-15) and its settings (AC-16): the app login reads the log and runs the two
/// functions but cannot write the log or read the outbox; no other role can run them; a project role reaches no
/// pipeline table; and every bad setting stops startup naming itself.
/// </summary>
public sealed class PipelineAccessTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("SELECT * FROM core.outbox_events")]
    [InlineData("UPDATE core.outbox_events SET type = 'x.y'")]
    [InlineData("DELETE FROM core.outbox_events")]
    [InlineData("INSERT INTO core.events (position, id, type, actor_type, payload, occurred_at, recorded_at) VALUES (99, gen_random_uuid(), 'x.y', 'system', '{}', now(), now())")]
    [InlineData("UPDATE core.events SET type = 'x.y'")]
    [InlineData("DELETE FROM core.events")]
    [InlineData("UPDATE core.event_log_state SET last_position = 99")]
    [InlineData("INSERT INTO core.event_log_state (id, last_position) VALUES (false, 0)")]
    public async Task The_app_login_cannot_write_the_log_or_read_the_outbox(string sql)
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner).StartAsync(Cancel);
        var app = AppLogin(factory);
        await AssertPostgresErrorAsync("42501", () => ExecuteAsync(app, sql, Cancel));
    }

    [Fact]
    public async Task The_app_login_reads_the_log_runs_both_functions_and_has_full_rights_on_the_queue()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner).StartAsync(Cancel);
        var app = AppLogin(factory);

        Assert.Equal(0L, await ScalarAsync<long>(app, "SELECT count(*) FROM core.events", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(app, "SELECT last_position FROM core.event_log_state", Cancel));
        Assert.Equal(0, await ScalarAsync<int>(app, "SELECT core.relay_outbox(10, now())", Cancel));
        Assert.Equal(0, await ScalarAsync<int>(app, "SELECT core.trim_events(now(), '{}'::text[], 10)", Cancel));
        await ExecuteAsync(app, """
            INSERT INTO core.jobs (id, kind, payload, state, run_at, attempts, created_at) VALUES (gen_random_uuid(), 'a.b', '{}', 'queued', now(), 0, now());
            UPDATE core.jobs SET attempts = 1;
            DELETE FROM core.jobs;
            SELECT count(*) FROM core.event_cursors, core.dead_events, core.schedules;
            """, Cancel);
    }

    [Fact]
    public async Task No_other_role_can_run_the_pipeline_functions_and_a_project_role_reaches_no_pipeline_table()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner).StartAsync(Cancel);
        var superuser = postgres.SuperuserFor(owner);
        var stranger = "stranger_" + Guid.NewGuid().ToString("N")[..8];
        await ExecuteAsync(superuser, $"CREATE ROLE {stranger} NOLOGIN; GRANT USAGE ON SCHEMA core TO {stranger}", Cancel);

        foreach (var call in new[] { "SELECT core.relay_outbox(10, now())", "SELECT core.trim_events(now(), '{}'::text[], 10)" })
        {
            await AssertPostgresErrorAsync("42501", () => AsRoleAsync(superuser, stranger, call));
        }

        var organization = await SeedOrganizationAsync(owner, Cancel);
        var project = await CreatedProjectAsync(factory.Services, organization, "Walled", Cancel);
        foreach (var table in new[] { "core.jobs", "core.events", "core.event_log_state", "core.event_cursors", "core.dead_events", "core.schedules" })
        {
            await using var tx = await TenantDatabaseOf(factory.Services).BeginAsync(project, DatabaseId.DefaultOf(project), TenantAccess.Bypass, null, Cancel);
            await AssertPostgresErrorAsync("42501", async () =>
            {
                await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table}", tx.Connection, tx.Transaction);
                await command.ExecuteScalarAsync(Cancel);
            });
        }

        await using var functionTx = await TenantDatabaseOf(factory.Services).BeginAsync(project, DatabaseId.DefaultOf(project), TenantAccess.Bypass, null, Cancel);
        await AssertPostgresErrorAsync("42501", async () =>
        {
            await using var command = new NpgsqlCommand("SELECT core.relay_outbox(10, now())", functionTx.Connection, functionTx.Transaction);
            await command.ExecuteScalarAsync(Cancel);
        });
    }

    [Theory]
    [InlineData("Events:PollInterval", "00:00:00.05")]
    [InlineData("Events:RelayBatchSize", "0")]
    [InlineData("Events:ConsumerBatchSize", "2001")]
    [InlineData("Events:ConsumerMaxAttempts", "21")]
    [InlineData("Events:Retention", "00:04:00")]
    [InlineData("Events:DeadRetention", "91.00:00:00")]
    [InlineData("Jobs:Concurrency", "65")]
    [InlineData("Jobs:PollInterval", "00:01:01")]
    [InlineData("Jobs:Lease", "00:00:09")]
    [InlineData("Jobs:ShutdownGrace", "00:05:01")]
    [InlineData("Jobs:DeadRetention", "00:59:00")]
    [InlineData("Scheduler:PollInterval", "00:00:00")]
    public async Task A_bad_pipeline_setting_stops_startup_and_names_the_setting(string setting, string value)
    {
        await using var factory = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase, settings: new Dictionary<string, string> { [setting] = value });
        var failure = factory.StartupValidationFailure()
            ?? throw new Xunit.Sdk.XunitException($"Expected startup to fail for {setting}. Logged:{Environment.NewLine}{factory.Logs.AllText}");
        Assert.Contains($"The setting {setting} must be between", failure.Message, StringComparison.Ordinal);
    }

    private static string AppLogin(OrvanoAppFactory factory) => factory.Services.GetRequiredService<DatabaseLogins>().AppConnectionString();

    private static async Task AsRoleAsync(string superuser, string role, string sql)
    {
        await using var connection = new NpgsqlConnection(superuser);
        await connection.OpenAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        await using (var setRole = new NpgsqlCommand($"SET LOCAL ROLE {role}", connection, transaction))
        {
            await setRole.ExecuteNonQueryAsync(Cancel);
        }

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteScalarAsync(Cancel);
    }
}
