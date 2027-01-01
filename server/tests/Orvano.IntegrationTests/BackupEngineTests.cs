using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Contracts;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Backups.Engine;
using Orvano.Modules.Backups.Persistence;
using Orvano.Wire;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The backup engine (spec 0092, AC-2 to AC-6) against real Postgres 17 and the real <c>pg_dump</c> (run through
/// <c>tools/pgtools-docker</c>): an instance backup holds an encrypted dump and the folder archives, its manifest is
/// signed and written last, and its run writes its events and audit rows.
/// </summary>
public sealed class BackupEngineTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Marker = "backup-marker-6a3f1c";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_instance_backup_is_encrypted_signed_and_restorable_in_parts()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.CreateClient();
        var (project, key) = await client.RowsProjectAsync(admin, CreateTable("notes"), AddColumn("notes", "body", "text"));
        await client.InsertAsync(key, project, "notes", new { body = Marker });
        Directory.CreateDirectory(Path.Combine(host.StorageRoot, "projects", "p1"));
        await File.WriteAllTextAsync(Path.Combine(host.StorageRoot, "projects", "p1", "blob"), Marker, Cancel);
        Directory.CreateDirectory(Path.Combine(host.StorageRoot, "tmp"));
        await File.WriteAllTextAsync(Path.Combine(host.StorageRoot, "tmp", "partial"), "left out", Cancel);

        var id = BackupId.New();
        BackupOutcome outcome;
        using (var scope = host.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
            outcome = await scope.ServiceProvider.GetRequiredService<BackupRunner>()
                .RunAsync(new BackupRequest(id, BackupKinds.Manual, null, Queued: false, RequestedBy: null), Cancel);
        }

        Assert.True(outcome.Succeeded, outcome.Run?.FailureReason);
        var folder = Path.Combine(host.BackupsRoot, id.ToString());
        var manifest = BackupManifest.TryParse(await File.ReadAllBytesAsync(Path.Combine(folder, BackupManifest.FileName), Cancel))!;
        Assert.Equal(["database", "storage"], manifest.Files.Select(f => f.Role));
        Assert.Contains(manifest.Projects, p => p.Id.ToString() == project && p.Fingerprint.Length == 64);
        Assert.Contains(manifest.Migrations, m => m.Schema == "backups");

        // Every file is ciphertext: neither a row's value nor a file's bytes appear in it.
        foreach (var file in manifest.Files)
        {
            var bytes = await File.ReadAllBytesAsync(Path.Combine(folder, file.Name), Cancel);
            Assert.Equal(file.Bytes, bytes.Length);
            Assert.Equal(file.Sha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            Assert.DoesNotContain(Marker, Encoding.Latin1.GetString(bytes), StringComparison.Ordinal);
        }

        Assert.DoesNotContain(Marker, await File.ReadAllTextAsync(Path.Combine(folder, BackupManifest.FileName), Cancel), StringComparison.Ordinal);
        Assert.False(Directory.EnumerateFiles(folder, "*.part").Any());

        // The key opens it: the manifest verifies, the dump is pg_dump's custom format, the archive holds the blob but not tmp/.
        using var opened = host.Services.GetRequiredService<BackupKeys>().Open(id.Value, manifest.MasterKeyId, manifest.WrappedKey);
        Assert.True(manifest.Verify(opened));
        Assert.False((manifest with { Skipped = manifest.Skipped + 1 }).Verify(opened));
        await using (var dump = opened.Decrypt(File.OpenRead(Path.Combine(folder, BackupManifest.DatabaseFile)), BackupManifest.DatabaseFile))
        {
            var head = new byte[5];
            await dump.ReadExactlyAsync(head, Cancel);
            Assert.Equal("PGDMP", Encoding.ASCII.GetString(head));
        }

        var names = new List<string>();
        await using (var archive = opened.Decrypt(File.OpenRead(Path.Combine(folder, BackupManifest.ArchiveFile("storage"))), BackupManifest.ArchiveFile("storage")))
        {
            using var reader = new TarReader(archive);
            while (await reader.GetNextEntryAsync(cancellationToken: Cancel) is { } entry)
            {
                names.Add(entry.Name);
                if (entry.Name == "projects/p1/blob")
                {
                    using var text = new StreamReader(entry.DataStream!);
                    Assert.Equal(Marker, await text.ReadToEndAsync(Cancel));
                }
            }
        }

        Assert.Contains("projects/p1/blob", names);
        Assert.DoesNotContain(names, n => n.StartsWith("tmp", StringComparison.Ordinal));

        // The run's row and its events, each with its audit row.
        Assert.Equal("succeeded", await ScalarAsync<string>(owner, "SELECT status FROM backups.runs WHERE id = $1", Cancel, id.Value));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM backups.run_projects WHERE run_id = $1", Cancel, id.Value));
        Assert.Equal(["backup.started", "backup.succeeded"],
            await ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE type LIKE 'backup.%' ORDER BY seq", Cancel));
        Assert.Equal(["backup.started", "backup.succeeded"],
            await ColumnAsync(owner, "SELECT action FROM core.audit_events WHERE target_type = 'backup' ORDER BY occurred_at, id", Cancel));
    }

    [Fact]
    public async Task A_backup_whose_fence_was_lost_on_the_way_fails_and_keeps_nothing()
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _ = host;

        // Ends the connection that holds the fence as soon as it does, as an idle limit or a firewall would.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        var cut = Task.Run(async () =>
        {
            while (await ScalarAsync<long>(postgres.SuperuserFor(owner), """
                SELECT count(pg_terminate_backend(pid)) FROM pg_locks
                WHERE locktype = 'advisory' AND granted AND mode = 'ExclusiveLock' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
                  AND ((classid::bigint << 32) | objid::bigint) = hashtextextended('orvano.backups.files', 0)
                """, stop.Token) == 0)
            {
                await Task.Delay(5, stop.Token);
            }
        }, stop.Token);

        var id = BackupId.New();
        BackupOutcome outcome;
        using (var scope = host.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
            outcome = await scope.ServiceProvider.GetRequiredService<BackupRunner>()
                .RunAsync(new BackupRequest(id, BackupKinds.Manual, null, Queued: false, RequestedBy: null), Cancel);
        }

        stop.CancelAfter(TimeSpan.FromSeconds(5));
        await cut;
        Assert.False(outcome.Succeeded);
        Assert.Equal("fence_busy", outcome.Run!.FailureReason);
        Assert.False(Directory.Exists(Path.Combine(host.BackupsRoot, id.ToString())));
    }

    [Fact]
    public async Task A_failing_dump_deletes_what_it_wrote_and_records_the_reason()
    {
        var tools = Path.Combine(Path.GetTempPath(), "orvano-missing-pgtools", Guid.NewGuid().ToString("N"));
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Backups:PgToolsPath"] = tools });
        await using var _ = host;
        var id = BackupId.New();
        BackupOutcome outcome;
        using (var scope = host.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
            outcome = await scope.ServiceProvider.GetRequiredService<BackupRunner>()
                .RunAsync(new BackupRequest(id, BackupKinds.Nightly, null, Queued: false, RequestedBy: null), Cancel);
        }

        Assert.False(outcome.Succeeded);
        Assert.Equal("dump_failed", outcome.Run!.FailureReason);
        Assert.False(Directory.Exists(Path.Combine(host.BackupsRoot, id.ToString())));
        Assert.Equal(["backup.started", "backup.failed"],
            await ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE type LIKE 'backup.%' ORDER BY seq", Cancel));
    }

    [Fact]
    public async Task A_project_backup_whose_project_has_no_schema_fails_and_dumps_nothing()
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _ = host;
        var id = BackupId.New();

        var outcome = await RunAsync(host, new BackupRequest(id, BackupKinds.Project, ProjectId.New(), Queued: false, RequestedBy: null));

        Assert.False(outcome.Succeeded);
        Assert.Equal("dump_failed", outcome.Run!.FailureReason);
        Assert.False(Directory.Exists(Path.Combine(host.BackupsRoot, id.ToString())));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM backups.run_projects", Cancel));
    }

    [Fact]
    public async Task A_table_changed_just_before_the_dump_reads_it_leaves_a_fingerprint_that_fits_the_dump()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.CreateClient();
        var (project, _) = await client.RowsProjectAsync(admin, CreateTable("notes"), AddColumn("notes", "body", "text"));
        var projectId = ProjectId.Parse(project, null);
        var schema = Orvano.Infrastructure.Database.ProjectSchema.SchemaName(projectId, DatabaseId.DefaultOf(projectId));
        var real = host.Services.GetRequiredService<ISchemaFingerprint>();
        var changing = new ChangingFingerprint(real, () => ExecuteAsync(owner, $"ALTER TABLE \"{schema}\".notes ALTER COLUMN body SET NOT NULL", Cancel));
        var id = BackupId.New();

        var outcome = await RunAsync(host, new BackupRequest(id, BackupKinds.Project, projectId, Queued: false, RequestedBy: null), changing);

        Assert.True(outcome.Succeeded);
        Assert.Equal(await real.ComputeAsync(projectId, Cancel), await ScalarAsync<string>(owner, "SELECT fingerprint FROM backups.run_projects WHERE run_id = $1", Cancel, id.Value));
        Assert.Equal([BackupManifest.DatabaseFile, BackupManifest.FileName],
            Directory.EnumerateFiles(Path.Combine(host.BackupsRoot, id.ToString())).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
    }

    private static async Task<BackupOutcome> RunAsync(OrvanoAppFactory host, BackupRequest request, params object[] services)
    {
        await using var scope = host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        return await ActivatorUtilities.CreateInstance<BackupRunner>(scope.ServiceProvider, services).RunAsync(request, Cancel);
    }

    /// <summary>The real fingerprints, with one change made right after the first is read, before <c>pg_dump</c> starts.</summary>
    private sealed class ChangingFingerprint(ISchemaFingerprint real, Func<Task> change) : ISchemaFingerprint
    {
        private int _reads;

        public async Task<string> ComputeAsync(ProjectId projectId, CancellationToken cancellationToken)
        {
            var fingerprint = await real.ComputeAsync(projectId, cancellationToken);
            if (Interlocked.Increment(ref _reads) == 1)
            {
                await change();
            }

            return fingerprint;
        }
    }
}
