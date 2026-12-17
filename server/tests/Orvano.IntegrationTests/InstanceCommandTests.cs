using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Modules.Backups.Commands;
using Orvano.Modules.Backups.Engine;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The upgrade's commands inside the image (spec 0095, AC-6 to AC-8) against real Postgres: <c>instance status</c> reads
/// the facts an upgrade checks, <c>instance migrate</c> applies what is pending and writes <c>instance.upgraded</c> with
/// its audit row, and a database migrated by a newer or rebuilt version is refused by both <c>instance migrate</c> and
/// startup with nothing changed.
/// </summary>
public sealed class InstanceCommandTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Backup = "bkp_01jf8k2m4q00000000000000a1";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Status_reports_the_versions_the_migrations_the_claim_the_backups_and_the_disk()
    {
        var (host, _, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;

        var (exit, lines) = await RunAsync(host, "instance", "status", "--json");
        Assert.True(exit == 0, string.Join('\n', lines));
        var result = Result(lines);
        Assert.Equal(UpgradeRules.MinimumFrom, result.GetProperty("minimum_upgrade_from").GetString());
        Assert.False(string.IsNullOrEmpty(result.GetProperty("orvano_version").GetString()));
        Assert.True(result.GetProperty("database").GetProperty("reachable").GetBoolean());
        Assert.StartsWith("17", result.GetProperty("database").GetProperty("server_version").GetString(), StringComparison.Ordinal);
        Assert.Equal("up_to_date", result.GetProperty("migrations").GetProperty("state").GetString());
        var schemas = result.GetProperty("migrations").GetProperty("schemas").EnumerateArray().ToList();
        Assert.Equal("core", schemas[0].GetProperty("schema").GetString());
        Assert.Contains(schemas, s => s.GetProperty("schema").GetString() == "backups" && s.GetProperty("applied").GetInt32() == 1);
        Assert.True(result.GetProperty("claimed").GetBoolean());
        Assert.False(result.GetProperty("restore_unfinished").GetBoolean());
        var backups = result.GetProperty("backups");
        Assert.False(backups.GetProperty("running").GetBoolean());
        Assert.Equal(JsonValueKind.Null, backups.GetProperty("last_succeeded").ValueKind);
        var disk = result.GetProperty("disk");
        Assert.True(disk.GetProperty("work_free_bytes").GetInt64() > 0);
        Assert.Equal(1L << 30, disk.GetProperty("work_needed_bytes").GetInt64());
        Assert.True(disk.GetProperty("estimate_bytes").GetInt64() > 0);

        // A backup is the estimate once it exists; a restore marker is reported, never a refusal here.
        (exit, lines) = await RunAsync(host, "backup", "create", "--kind", "pre_upgrade");
        Assert.True(exit == 0, string.Join('\n', lines));
        var created = Result(lines);
        var expires = created.GetProperty("expires_at").GetDateTimeOffset();
        Assert.InRange(expires - DateTimeOffset.UtcNow, TimeSpan.FromDays(13.9), TimeSpan.FromDays(14.1));
        Directory.CreateDirectory(Path.Combine(host.BackupsRoot, "tmp"));
        await File.WriteAllTextAsync(Path.Combine(host.BackupsRoot, "tmp", "restore-in-progress.json"), "{}", Cancel);

        (exit, lines) = await RunAsync(host, "instance", "status");
        Assert.Equal(0, exit);
        result = Result(lines);
        Assert.True(result.GetProperty("restore_unfinished").GetBoolean());
        var last = result.GetProperty("backups").GetProperty("last_succeeded");
        Assert.Equal(created.GetProperty("backup_id").GetString(), last.GetProperty("id").GetString());
        Assert.Equal("pre_upgrade", last.GetProperty("kind").GetString());
        Assert.Equal(created.GetProperty("total_bytes").GetInt64(), result.GetProperty("disk").GetProperty("estimate_bytes").GetInt64());

        // And migrate refuses while the marker is there.
        (exit, lines) = await RunAsync(host, "instance", "migrate", "--from", "0.1.0", "--backup", Backup);
        Assert.Equal(1, exit);
        Assert.Equal("restore_unfinished", Error(lines).GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_run_a_crash_left_running_is_no_running_backup_and_backup_create_ends_it()
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;

        // A pre_upgrade backup whose process was killed: its row says running, but nothing holds the run lock.
        var stale = BackupId.New();
        await ExecuteAsync(owner, """
            INSERT INTO backups.runs (id, kind, status, target, created_at, started_at, orvano_version)
            VALUES ($1, 'pre_upgrade', 'running', 'local', now() - interval '1 hour', now() - interval '1 hour', '0.3.0')
            """, Cancel, stale.Value);
        var (exit, lines) = await RunAsync(host, "instance", "status");
        Assert.True(exit == 0, string.Join('\n', lines));
        Assert.False(Result(lines).GetProperty("backups").GetProperty("running").GetBoolean());

        // A live backup or restore holds the run lock, and only that counts as running (AC-11, backup_running).
        var held = await BackupLocks.TryTakeRunAsync(host.Services.GetRequiredService<NpgsqlDataSource>(), Cancel);
        Assert.NotNull(held);
        await using (held)
        {
            (exit, lines) = await RunAsync(host, "instance", "status");
            Assert.Equal(0, exit);
            Assert.True(Result(lines).GetProperty("backups").GetProperty("running").GetBoolean());
        }

        // The resumed upgrade's backup create ends the stale run as interrupted before its own.
        (exit, lines) = await RunAsync(host, "backup", "create", "--kind", "pre_upgrade");
        Assert.True(exit == 0, string.Join('\n', lines));
        Assert.Equal(["failed interrupted"], await ColumnAsync(owner, "SELECT status || ' ' || failure_reason FROM backups.runs WHERE id = $1", Cancel, stale.Value));
    }

    [Fact]
    public async Task Migrate_applies_what_is_pending_and_writes_instance_upgraded_with_its_audit_row()
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;

        // Take the backups schema's history away (and its tables), as if this version added it.
        await ExecuteAsync(owner, "DROP SCHEMA backups CASCADE", Cancel);
        var (exit, lines) = await RunAsync(host, "instance", "status");
        Assert.Equal(0, exit);
        Assert.Equal("pending", Result(lines).GetProperty("migrations").GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, Result(lines).GetProperty("backups").ValueKind);

        (exit, lines) = await RunAsync(host, "instance", "migrate", "--from", "v0.3.1", "--backup", Backup, "--json");
        Assert.True(exit == 0, string.Join('\n', lines));
        Assert.Contains("""{"stage":"migrate"}""", lines);
        var result = Result(lines);
        Assert.Equal(1, result.GetProperty("migrations_applied").GetInt32());
        Assert.Equal("up_to_date", result.GetProperty("state").GetString());
        Assert.Contains(result.GetProperty("schemas").EnumerateArray(), s => s.GetProperty("schema").GetString() == "backups" && s.GetProperty("applied").GetInt32() == 1);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM backups.runs", Cancel));

        var payload = await ScalarAsync<string>(owner, "SELECT payload::text FROM core.outbox_events WHERE type = 'instance.upgraded'", Cancel);
        using (var json = JsonDocument.Parse(payload!))
        {
            Assert.Equal("0.3.1", json.RootElement.GetProperty("from_version").GetString());
            Assert.Equal(Backup, json.RootElement.GetProperty("backup_id").GetString());
            Assert.Equal(1, json.RootElement.GetProperty("migrations_applied").GetInt32());
        }

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'instance.upgraded' AND actor_type = 'system'", Cancel));

        // A rerun has nothing to apply and writes the event again with 0.
        (exit, lines) = await RunAsync(host, "instance", "migrate", "--from", "0.3.1", "--backup", Backup);
        Assert.Equal(0, exit);
        Assert.Equal(0, Result(lines).GetProperty("migrations_applied").GetInt32());
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'instance.upgraded'", Cancel));

        (exit, _) = await RunAsync(host, "instance", "migrate", "--from", "nope", "--backup", Backup);
        Assert.Equal(2, exit);
        (exit, _) = await RunAsync(host, "instance", "migrate", "--from", "0.3.1");
        Assert.Equal(2, exit);
    }

    [Fact]
    public async Task A_rebuilt_or_newer_database_is_refused_by_migrate_and_by_startup_with_nothing_changed()
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using (host)
        {
            // An ID this image does not know: a newer Orvano migrated the backups schema.
            await ExecuteAsync(owner, "INSERT INTO backups.__ef_migrations_history (migration_id, product_version) VALUES ('29990101000000_Later', '10.0.0')", Cancel);
            var (exit, lines) = await RunAsync(host, "instance", "migrate", "--from", "0.3.1", "--backup", Backup);
            Assert.Equal(1, exit);
            Assert.Equal("newer_database", Error(lines).GetProperty("reason").GetString());
            Assert.Contains("backups", Error(lines).GetProperty("message").GetString(), StringComparison.Ordinal);

            // Its own baseline gone too: the schema was rebuilt between the two versions.
            await ExecuteAsync(owner, "DELETE FROM backups.__ef_migrations_history WHERE migration_id LIKE '%InitialBackups'", Cancel);
            (exit, lines) = await RunAsync(host, "instance", "status");
            Assert.Equal(0, exit);
            var backups = Result(lines).GetProperty("migrations").GetProperty("schemas").EnumerateArray().Single(s => s.GetProperty("schema").GetString() == "backups");
            Assert.Equal(["29990101000000_Later"], backups.GetProperty("unknown_ids").EnumerateArray().Select(e => e.GetString()));
            (exit, lines) = await RunAsync(host, "instance", "migrate", "--from", "0.3.1", "--backup", Backup);
            Assert.Equal(1, exit);
            Assert.Equal("baseline_changed", Error(lines).GetProperty("reason").GetString());
            Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'instance.upgraded'", Cancel));
            Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM backups.__ef_migrations_history", Cancel));
        }

        await using var second = new OrvanoAppFactory(owner);
        await second.WaitForStopAsync(Cancel);
        var fatal = Assert.Single(second.Logs.Entries, e => e.Level == LogLevel.Critical);
        Assert.Contains("cannot be migrated in place", fatal.Message, StringComparison.Ordinal);
        Assert.Contains("backups", fatal.Message, StringComparison.Ordinal);
        Assert.False(second.Readiness.IsReady);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM backups.__ef_migrations_history", Cancel));
        Environment.ExitCode = 0;
    }

    [Fact]
    public async Task Status_answers_with_an_unreachable_database()
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        var database = new Npgsql.NpgsqlConnectionStringBuilder(owner).Database;
        await ExecuteAsync(postgres.SuperuserConnectionString, $"ALTER DATABASE \"{database}\" WITH ALLOW_CONNECTIONS false", Cancel);
        try
        {
            await ExecuteAsync(postgres.SuperuserConnectionString, $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{database}'", Cancel);
            Npgsql.NpgsqlConnection.ClearAllPools();
            var (exit, lines) = await RunAsync(host, "instance", "status");
            Assert.True(exit == 0, string.Join('\n', lines));
            var result = Result(lines);
            Assert.False(result.GetProperty("database").GetProperty("reachable").GetBoolean());
            Assert.Equal(JsonValueKind.Null, result.GetProperty("migrations").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("backups").ValueKind);
            Assert.Equal(JsonValueKind.Null, result.GetProperty("claimed").ValueKind);
        }
        finally
        {
            await ExecuteAsync(postgres.SuperuserConnectionString, $"ALTER DATABASE \"{database}\" WITH ALLOW_CONNECTIONS true", Cancel);
        }
    }

    private static async Task<(int Exit, List<string> Lines)> RunAsync(OrvanoAppFactory host, params string[] args)
    {
        using var output = new StringWriter();
        var exit = await BackupCommands.RunAsync(host.Services, args, output, Cancel);
        return (exit, [.. output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]);
    }

    private static JsonElement Result(List<string> lines) => Last(lines).GetProperty("result");

    private static JsonElement Error(List<string> lines) => Last(lines).GetProperty("error");

    private static JsonElement Last(List<string> lines) => JsonDocument.Parse(lines[^1]).RootElement.Clone();
}
