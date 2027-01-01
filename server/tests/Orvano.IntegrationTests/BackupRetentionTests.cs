using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Backups.Commands;
using Orvano.Modules.Backups.Jobs;
using Orvano.Modules.Backups.Targets;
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

    [Fact]
    public async Task A_backup_a_restore_asked_for_while_the_trim_ran_is_kept()
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        var first = await CreateAsync(host);
        var second = await CreateAsync(host);
        var newest = await CreateAsync(host);
        await ExecuteAsync(owner, "UPDATE backups.runs SET expires_at = now() - interval '2 hours', finished_at = finished_at - interval '2 minutes' WHERE id = $1", Cancel, first.Value);
        await ExecuteAsync(owner, "UPDATE backups.runs SET expires_at = now() - interval '1 hour', finished_at = finished_at - interval '1 minute' WHERE id = $1", Cancel, second.Value);

        // The trim has its list; while it deletes the first, a restore of the second commits.
        await TrimAsync(host, id => id != first ? Task.CompletedTask : ExecuteAsync(owner,
            "INSERT INTO backups.restores (id, project_id, backup_id, status, requested_by, created_at) VALUES ($1, $2, $3, 'queued', $4, now())", Cancel,
            RestoreId.New().Value, Guid.NewGuid(), second.Value, Guid.NewGuid()));

        Assert.False(Directory.Exists(Path.Combine(host.BackupsRoot, first.ToString())));
        Assert.True(Directory.Exists(Path.Combine(host.BackupsRoot, second.ToString())));
        Assert.Equal([second.Value.ToString(), newest.Value.ToString()], await ColumnAsync(owner, "SELECT id::text FROM backups.runs ORDER BY created_at", Cancel));
    }

    [Fact]
    public async Task A_queued_restore_whose_backup_is_gone_ends_failed()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        using var client = host.CreateClient();
        var project = ProjectId.Parse(await client.CreateProjectIdAsync(admin, "Restored", Cancel), null);
        var id = RestoreId.New();
        await ExecuteAsync(owner, "INSERT INTO backups.restores (id, project_id, status, requested_by, created_at) VALUES ($1, $2, 'queued', $3, now())", Cancel,
            id.Value, project.Value, Guid.NewGuid());

        await RunAsync<RestoreProjectJob, RestoreProject>(host, new RestoreProject(id));

        Assert.Equal(["failed download_failed"], await ColumnAsync(owner, "SELECT status || ' ' || failure_reason FROM backups.restores", Cancel));
        Assert.Equal(["db_restore.failed"], await ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE type LIKE 'db_restore.%'", Cancel));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_old_failed_runs_files_go_before_its_row(bool deletes)
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        var id = BackupId.New();
        await ExecuteAsync(owner, """
            INSERT INTO backups.runs (id, kind, status, target, created_at, finished_at, orvano_version, failure_reason)
            VALUES ($1, 'manual', 'failed', 'local', now() - interval '30 days', now() - interval '30 days', '0.3.0', 'internal')
            """, Cancel, id.Value);
        var folder = Path.Combine(host.BackupsRoot, id.ToString());
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "manifest.json"), "{}", Cancel);

        await TrimAsync(host, _ => deletes ? Task.CompletedTask : throw new BackupTargetException("target_unavailable", "The test's target does not answer."));

        Assert.Equal(!deletes, Directory.Exists(folder));
        Assert.Equal(deletes ? 0L : 1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM backups.runs", Cancel));
    }

    private static async Task TrimAsync(OrvanoAppFactory host, Func<BackupId, Task> beforeDelete)
    {
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        var target = new WatchedTarget(scope.ServiceProvider.GetRequiredService<IBackupTarget>(), beforeDelete);
        var expiry = ActivatorUtilities.CreateInstance<BackupExpiry>(scope.ServiceProvider, target);
        await ActivatorUtilities.CreateInstance<TrimBackupsJob>(scope.ServiceProvider, target, expiry)
            .HandleAsync(new JobContext<NoPayload>(JobId.New(), new NoPayload(), 1, null, null, DateTimeOffset.UtcNow), Cancel);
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

    /// <summary>The real target, telling the test about each delete first.</summary>
    private sealed class WatchedTarget(IBackupTarget inner, Func<BackupId, Task> beforeDelete) : IBackupTarget
    {
        public string Name => inner.Name;

        public Task<IBackupWriter> BeginAsync(BackupId id, CancellationToken cancellationToken) => inner.BeginAsync(id, cancellationToken);

        public Task<byte[]?> ReadManifestAsync(BackupId id, CancellationToken cancellationToken) => inner.ReadManifestAsync(id, cancellationToken);

        public Task<Stream> OpenReadAsync(BackupId id, string fileName, CancellationToken cancellationToken) => inner.OpenReadAsync(id, fileName, cancellationToken);

        public Task<IReadOnlyList<(BackupId Id, DateTimeOffset LastWrite, bool Complete)>> ListAsync(CancellationToken cancellationToken) => inner.ListAsync(cancellationToken);

        public async Task DeleteAsync(BackupId id, CancellationToken cancellationToken)
        {
            await beforeDelete(id);
            await inner.DeleteAsync(id, cancellationToken);
        }

        public Task CleanLeftoversAsync(DateTimeOffset before, CancellationToken cancellationToken) => inner.CleanLeftoversAsync(before, cancellationToken);
    }
}
