using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Backups.Commands;
using Orvano.Modules.Backups.Jobs;
using Orvano.Wire;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The retention (spec 0092, AC-7) against real Postgres and real backups: <c>backups.trim</c> expires a succeeded
/// backup past <c>expires_at</c> files first, then its row with <c>backup.expired</c>, keeps the newest succeeded instance
/// backup whatever its age, deletes old failed rows and crash leftovers, and <c>backups.forget_project</c> deletes a
/// deleted project's own backups.
/// </summary>
public sealed class BackupRetentionTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_trim_expires_old_backups_but_keeps_the_newest_instance_backup()
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        var older = await CreateAsync(host);
        var newest = await CreateAsync(host);
        await ExecuteAsync(owner, "UPDATE backups.runs SET expires_at = now() - interval '1 hour', finished_at = finished_at - interval '1 minute' WHERE id = $1", Cancel, older.Value);
        await ExecuteAsync(owner, "UPDATE backups.runs SET expires_at = now() - interval '1 hour' WHERE id = $1", Cancel, newest.Value);

        // A failed row past the retention, a leftover folder with no manifest and no row, and a fresh one.
        var failed = BackupId.New();
        await ExecuteAsync(owner, """
            INSERT INTO backups.runs (id, kind, status, target, created_at, finished_at, orvano_version, failure_reason)
            VALUES ($1, 'manual', 'failed', 'local', now() - interval '30 days', now() - interval '30 days', '0.3.0', 'dump_failed')
            """, Cancel, failed.Value);
        var leftover = Path.Combine(host.BackupsRoot, BackupId.New().ToString());
        Directory.CreateDirectory(leftover);
        await File.WriteAllTextAsync(Path.Combine(leftover, "database.dump.orvbk.part"), "partial", Cancel);
        Directory.SetLastWriteTimeUtc(leftover, DateTime.UtcNow.AddDays(-2));
        var fresh = Path.Combine(host.BackupsRoot, BackupId.New().ToString());
        Directory.CreateDirectory(fresh);

        await RunAsync<TrimBackupsJob, NoPayload>(host, new NoPayload());

        Assert.False(Directory.Exists(Path.Combine(host.BackupsRoot, older.ToString())));
        Assert.True(Directory.Exists(Path.Combine(host.BackupsRoot, newest.ToString())));
        Assert.Equal([newest.Value.ToString()], await ColumnAsync(owner, "SELECT id::text FROM backups.runs ORDER BY created_at", Cancel));
        Assert.False(Directory.Exists(leftover));
        Assert.True(Directory.Exists(fresh));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'backup.expired'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'backup.expired' AND target_id = $1", Cancel, older.ToString()));
    }

    [Fact]
    public async Task A_deleted_projects_own_backups_are_deleted()
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        var project = ProjectId.New();
        var id = BackupId.New();
        await ExecuteAsync(owner, """
            INSERT INTO backups.runs (id, kind, project_id, status, target, created_at, started_at, finished_at, expires_at, orvano_version)
            VALUES ($1, 'project', $2, 'succeeded', 'local', now(), now(), now(), now() + interval '7 days', '0.3.0')
            """, Cancel, id.Value, project.Value);
        var folder = Path.Combine(host.BackupsRoot, id.ToString());
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "manifest.json"), "{}", Cancel);

        await RunAsync<ForgetProjectBackupsJob, BackupProjectRef>(host, new BackupProjectRef(project));

        Assert.False(Directory.Exists(folder));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM backups.runs", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'backup.expired' AND project_id = $1", Cancel, project.Value));
    }

    private static async Task<BackupId> CreateAsync(OrvanoAppFactory host)
    {
        using var output = new StringWriter();
        Assert.Equal(0, await BackupCommands.RunAsync(host.Services, ["backup", "create"], output, Cancel));
        var last = output.ToString().Trim().Split('\n')[^1];
        using var document = System.Text.Json.JsonDocument.Parse(last);
        return BackupId.Parse(document.RootElement.GetProperty("result").GetProperty("backup_id").GetString()!, null);
    }

    private static async Task RunAsync<TJob, TPayload>(OrvanoAppFactory host, TPayload payload)
        where TJob : IJobHandler<TPayload>
    {
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        var job = ActivatorUtilities.CreateInstance<TJob>(scope.ServiceProvider);
        await job.HandleAsync(new JobContext<TPayload>(JobId.New(), payload, 1, null, null, DateTimeOffset.UtcNow), Cancel);
    }
}
