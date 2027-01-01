using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Backups.Commands;
using Orvano.Modules.Backups.Engine;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The commands inside the image and the instance restore (spec 0092, AC-14 and AC-15) against real Postgres 17 and the
/// real <c>pg_dump</c> and <c>pg_restore</c>: a backup made by <c>backup create</c> verifies, a changed file fails the
/// verify, and <c>backup restore</c> takes a safety backup, brings back the rows and the files, records the backups and
/// writes <c>instance.restored</c>; while its marker exists <c>orvano</c> refuses to start.
/// </summary>
public sealed class BackupRestoreTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Kept = "restore-kept-71c2";
    private const string Later = "restore-later-9d04";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_restore_brings_back_the_rows_and_files_and_records_the_backups()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        using var client = host.CreateClient();
        await MayRecreateDatabaseAsync(owner);
        var (project, key) = await client.RowsProjectAsync(admin, CreateTable("notes"), AddColumn("notes", "body", "text"));
        await client.InsertAsync(key, project, "notes", new { body = Kept });
        var blob = Path.Combine(host.StorageRoot, "projects", "p1", "blob");
        Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
        await File.WriteAllTextAsync(blob, Kept, Cancel);

        var (exit, lines) = await RunAsync(host, "backup", "create");
        Assert.Equal(0, exit);
        var backupId = Result(lines).GetProperty("backup_id").GetString()!;

        // What changes after the backup: a row, a new file, a deleted file.
        await client.InsertAsync(key, project, "notes", new { body = Later });
        await File.WriteAllTextAsync(Path.Combine(host.StorageRoot, "projects", "p1", "later"), Later, Cancel);
        File.Delete(blob);

        (exit, lines) = await RunAsync(host, "backup", "list");
        Assert.Equal(0, exit);
        var listed = Result(lines).GetProperty("backups").EnumerateArray().Single(b => b.GetProperty("id").GetString() == backupId);
        Assert.True(listed.GetProperty("usable").GetBoolean());

        (exit, lines) = await RunAsync(host, "backup", "verify", backupId);
        Assert.Equal(0, exit);
        Assert.Equal("manual", Result(lines).GetProperty("kind").GetString());

        (exit, lines) = await RunAsync(host, "backup", "restore", backupId);
        Assert.True(exit == 0, string.Join('\n', lines));
        Assert.Contains("""{"stage":"restore_dump"}""", lines);
        var result = Result(lines);
        Assert.Equal(backupId, result.GetProperty("backup_id").GetString());
        var safetyId = result.GetProperty("safety_backup_id").GetString()!;
        Assert.StartsWith("bkp_", safetyId, StringComparison.Ordinal);

        // The rows and files are those of the backup; the restore marker is gone.
        var schema = ProjectSchema.SchemaName(ProjectId.Parse(project, null), DatabaseId.DefaultOf(ProjectId.Parse(project, null)));
        Assert.Equal([Kept], await ColumnAsync(owner, $"SELECT body FROM \"{schema}\".notes ORDER BY body", Cancel));
        Assert.Equal(Kept, await File.ReadAllTextAsync(blob, Cancel));
        Assert.False(File.Exists(Path.Combine(host.StorageRoot, "projects", "p1", "later")));
        Assert.False(File.Exists(Path.Combine(host.BackupsRoot, "tmp", "restore-in-progress.json")));

        // Both backups are recorded as succeeded (the dump caught the restored one running), and the restore wrote its
        // event with its audit row.
        Assert.Equal("succeeded", await ScalarAsync<string>(owner, "SELECT status FROM backups.runs WHERE id = $1", Cancel, BackupId.Parse(backupId, null).Value));
        Assert.Equal("succeeded", await ScalarAsync<string>(owner, "SELECT status FROM backups.runs WHERE id = $1", Cancel, BackupId.Parse(safetyId, null).Value));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'instance.restored'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'instance.restored'", Cancel));

        // The project's roles were repaired: its key still reads its rows through the API.
        var read = await client.SendAsync(Rows(key, project, "notes"), Cancel);
        Assert.Equal(System.Net.HttpStatusCode.OK, read.StatusCode);
        Assert.Contains(Kept, await read.Content.ReadAsStringAsync(Cancel), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("backup", "create")]
    [InlineData("instance", "migrate", "--from", "0.1.0", "--backup")]
    public async Task A_command_that_cannot_reach_the_database_answers_an_error_line(params string[] args)
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        var name = new Npgsql.NpgsqlConnectionStringBuilder(owner).Database;
        await ExecuteAsync(postgres.SuperuserConnectionString, $"ALTER DATABASE \"{name}\" WITH ALLOW_CONNECTIONS false", Cancel);
        await ExecuteAsync(postgres.SuperuserConnectionString, "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = $1", Cancel, name!);
        try
        {
            var (exit, lines) = await RunAsync(host, args[0] == "instance" ? [.. args, BackupId.New().ToString()] : args);

            Assert.Equal(1, exit);
            Assert.Equal("database_unreachable", Error(lines).GetProperty("reason").GetString());
        }
        finally
        {
            await ExecuteAsync(postgres.SuperuserConnectionString, $"ALTER DATABASE \"{name}\" WITH ALLOW_CONNECTIONS true", Cancel);
        }
    }

    [Fact]
    public async Task A_backup_restored_from_a_folder_this_servers_target_does_not_hold_is_not_listed()
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        await MayRecreateDatabaseAsync(owner);
        var (exit, lines) = await RunAsync(host, "backup", "create");
        Assert.Equal(0, exit);
        var backupId = Result(lines).GetProperty("backup_id").GetString()!;
        var source = Directory.CreateTempSubdirectory("orvano-backup-source-").FullName;
        try
        {
            Directory.Move(Path.Combine(host.BackupsRoot, backupId), Path.Combine(source, backupId));

            (exit, lines) = await RunAsync(host, "backup", "restore", backupId, "--source", source);

            Assert.True(exit == 0, string.Join('\n', lines));
            var safetyId = BackupId.Parse(Result(lines).GetProperty("safety_backup_id").GetString()!, null);
            Assert.Equal([$"{safetyId.Value} succeeded"], await ColumnAsync(owner, "SELECT id || ' ' || status FROM backups.runs", Cancel));
            Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'instance.restored'", Cancel));
        }
        finally
        {
            Directory.Delete(source, recursive: true);
        }
    }

    [Fact]
    public async Task A_changed_file_fails_the_verify_and_the_restore_changes_nothing()
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        var (exit, lines) = await RunAsync(host, "backup", "create");
        Assert.Equal(0, exit);
        var backupId = Result(lines).GetProperty("backup_id").GetString()!;
        var dump = Path.Combine(host.BackupsRoot, backupId, "database.dump.orvbk");
        var bytes = await File.ReadAllBytesAsync(dump, Cancel);
        bytes[^10] ^= 0x01;
        await File.WriteAllBytesAsync(dump, bytes, Cancel);

        (exit, lines) = await RunAsync(host, "backup", "verify", backupId);
        Assert.Equal(1, exit);
        Assert.Equal("verify_failed", Error(lines).GetProperty("reason").GetString());

        var before = await ScalarAsync<long>(owner, "SELECT count(*) FROM backups.runs", Cancel);
        (exit, lines) = await RunAsync(host, "backup", "restore", backupId);
        Assert.Equal(1, exit);
        Assert.Equal("verify_failed", Error(lines).GetProperty("reason").GetString());
        Assert.Equal(before, await ScalarAsync<long>(owner, "SELECT count(*) FROM backups.runs", Cancel));
        Assert.False(File.Exists(Path.Combine(host.BackupsRoot, "tmp", "restore-in-progress.json")));

        (exit, lines) = await RunAsync(host, "backup", "verify", "bkp_01jf8k2m4q00000000000000a1");
        Assert.Equal(1, exit);
        Assert.Equal("not_found", Error(lines).GetProperty("reason").GetString());

        (exit, _) = await RunAsync(host, "backup", "restore");
        Assert.Equal(2, exit);
    }

    [Fact]
    public async Task An_owner_login_that_may_not_recreate_the_database_is_refused_before_anything_changes()
    {
        // The test owner login has no CREATEDB until a test grants it, like an external Postgres's limited login.
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        var (exit, lines) = await RunAsync(host, "backup", "create");
        Assert.Equal(0, exit);
        var backupId = Result(lines).GetProperty("backup_id").GetString()!;
        var projects = await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.projects", Cancel);

        (exit, lines) = await RunAsync(host, "backup", "restore", backupId);
        Assert.Equal(1, exit);
        var error = Error(lines);
        Assert.Equal("privileges", error.GetProperty("reason").GetString());
        Assert.Contains("--into-empty", error.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Equal(projects, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.projects", Cancel));
        Assert.False(File.Exists(Path.Combine(host.BackupsRoot, "tmp", "restore-in-progress.json")));
    }

    [Fact]
    public async Task A_rerun_takes_the_safety_backup_again_unless_the_run_before_reached_the_database()
    {
        // No CREATEDB, so each restore stops at the drop: the test sees what it did before it.
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        var (exit, lines) = await RunAsync(host, "backup", "create");
        Assert.Equal(0, exit);
        var backupId = Result(lines).GetProperty("backup_id").GetString()!;
        var marker = Path.Combine(host.BackupsRoot, "tmp", "restore-in-progress.json");
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);

        // A run that stopped during its safety backup changed nothing: this one takes the safety backup again.
        await File.WriteAllTextAsync(marker,
            $$"""{"backup_id":"{{backupId}}","started_at":"2026-12-15T12:00:00+00:00","safety_backup_id":null,"database_changing":false}""", Cancel);
        (exit, lines) = await RunAsync(host, "backup", "restore", backupId);
        Assert.Equal(1, exit);
        Assert.Equal("privileges", Error(lines).GetProperty("reason").GetString());
        Assert.Contains("""{"stage":"safety_backup"}""", lines);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM backups.runs WHERE kind = 'pre_restore' AND status = 'succeeded'", Cancel));
        Assert.False(File.Exists(marker));

        // A run that reached the database keeps its safety backup and its marker, and takes no second one.
        var planted = BackupId.New().ToString();
        await File.WriteAllTextAsync(marker,
            $$"""{"backup_id":"{{backupId}}","started_at":"2026-12-15T12:00:00+00:00","safety_backup_id":"{{planted}}","database_changing":true}""", Cancel);
        (exit, lines) = await RunAsync(host, "backup", "restore", backupId);
        Assert.Equal(1, exit);
        Assert.Equal("privileges", Error(lines).GetProperty("reason").GetString());
        Assert.Equal(planted, Error(lines).GetProperty("safety_backup_id").GetString());
        Assert.DoesNotContain("""{"stage":"safety_backup"}""", lines);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM backups.runs WHERE kind = 'pre_restore'", Cancel));
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public async Task A_rerun_into_empty_goes_on_once_the_database_was_emptied_by_hand()
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        var (exit, lines) = await RunAsync(host, "backup", "create");
        Assert.Equal(0, exit);
        var backupId = Result(lines).GetProperty("backup_id").GetString()!;

        // A restore that reached the database and stopped there.
        var marker = Path.Combine(host.BackupsRoot, "tmp", "restore-in-progress.json");
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        await File.WriteAllTextAsync(marker,
            $$"""{"backup_id":"{{backupId}}","started_at":"2026-12-15T12:00:00+00:00","safety_backup_id":null,"database_changing":true}""", Cancel);

        (exit, lines) = await RunAsync(host, "backup", "restore", backupId, "--into-empty");
        Assert.Equal(1, exit);
        Assert.Equal("not_empty", Error(lines).GetProperty("reason").GetString());
        Assert.Contains("orvano server restore --abandon", Error(lines).GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.True(File.Exists(marker));

        // The operator empties the database, then runs the same restore again.
        var emptied = new NpgsqlConnectionStringBuilder(postgres.SuperuserConnectionString) { Database = new NpgsqlConnectionStringBuilder(owner).Database };
        await ExecuteAsync(emptied.ConnectionString, """
            DO $$
            DECLARE s text;
            BEGIN
                FOR s IN SELECT nspname FROM pg_namespace WHERE nspname !~ '^pg_' AND nspname NOT IN ('information_schema', 'public') LOOP
                    EXECUTE format('DROP SCHEMA %I CASCADE', s);
                END LOOP;
            END $$
            """, Cancel);

        (exit, lines) = await RunAsync(host, "backup", "restore", backupId, "--into-empty");
        Assert.True(exit == 0, string.Join('\n', lines));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'instance.restored'", Cancel));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task A_folder_setting_that_ends_in_a_slash_restores_its_files()
    {
        var root = Path.Combine(Path.GetTempPath(), "orvano-storage-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel,
                new Dictionary<string, string> { ["Storage:Backend"] = "local", ["Storage:RootPath"] = root + "/" });
            await using var hostScope = host;
            await MayRecreateDatabaseAsync(owner);
            var blob = Path.Combine(root, "projects", "p1", "blob");
            Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
            await File.WriteAllTextAsync(blob, Kept, Cancel);
            var (exit, lines) = await RunAsync(host, "backup", "create");
            Assert.Equal(0, exit);
            File.Delete(blob);

            (exit, lines) = await RunAsync(host, "backup", "restore", Result(lines).GetProperty("backup_id").GetString()!);
            Assert.True(exit == 0, string.Join('\n', lines));
            Assert.Equal(Kept, await File.ReadAllTextAsync(blob, Cancel));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("../outside", TarEntryType.RegularFile)]
    [InlineData("projects/link", TarEntryType.SymbolicLink)]
    [InlineData("projects/sparse", TarEntryType.SparseFile)]
    [InlineData(null, TarEntryType.RegularFile)]
    public async Task A_backup_whose_content_cannot_be_put_back_is_refused_before_anything_changes(string? entry, TarEntryType type)
    {
        var (host, owner, _) = await ProjectTestSupport.StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Storage:Backend"] = "local" });
        await using var hostScope = host;
        await MayRecreateDatabaseAsync(owner);
        var blob = Path.Combine(host.StorageRoot, "projects", "p1", "blob");
        Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
        await File.WriteAllTextAsync(blob, Kept, Cancel);
        var (exit, lines) = await RunAsync(host, "backup", "create");
        Assert.Equal(0, exit);
        var backupId = Result(lines).GetProperty("backup_id").GetString()!;
        await RewriteAsync(host, backupId, entry, type);

        (exit, lines) = await RunAsync(host, "backup", "verify", backupId);
        Assert.Equal(1, exit);
        Assert.Equal("verify_failed", Error(lines).GetProperty("reason").GetString());

        await ExecuteAsync(owner, "CREATE TABLE public.still_here ()", Cancel);
        (exit, lines) = await RunAsync(host, "backup", "restore", backupId);
        Assert.Equal(1, exit);
        Assert.Equal("verify_failed", Error(lines).GetProperty("reason").GetString());
        Assert.Equal(["""{"stage":"verify"}"""], lines[..^1]);
        Assert.True(await ScalarAsync<bool>(owner, "SELECT to_regclass('public.still_here') IS NOT NULL", Cancel));
        Assert.Equal(Kept, await File.ReadAllTextAsync(blob, Cancel));
        Assert.False(File.Exists(Path.Combine(host.BackupsRoot, "tmp", "restore-in-progress.json")));
    }

    [Fact]
    public async Task Orvano_refuses_to_start_while_a_restore_marker_exists_until_it_is_abandoned()
    {
        var (host, _, _) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var hostScope = host;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Backups:LocalPath"] = host.BackupsRoot }).Build();
        Assert.Null(BackupCommands.RestoreUnfinished(configuration));

        Directory.CreateDirectory(Path.Combine(host.BackupsRoot, "tmp"));
        await File.WriteAllTextAsync(Path.Combine(host.BackupsRoot, "tmp", "restore-in-progress.json"), "{}", Cancel);
        Assert.Equal("A restore did not finish: run orvano server restore again", BackupCommands.RestoreUnfinished(configuration));

        var (exit, lines) = await RunAsync(host, "backup", "restore", "--abandon");
        Assert.Equal(0, exit);
        Assert.True(Result(lines).GetProperty("abandoned").GetBoolean());
        Assert.Null(BackupCommands.RestoreUnfinished(configuration));
    }

    // Gives a backup a storage archive with one entry, or no database dump, sealed and signed as Orvano does it.
    private static async Task RewriteAsync(OrvanoAppFactory host, string backupId, string? entry, TarEntryType type)
    {
        var folder = Path.Combine(host.BackupsRoot, backupId);
        var path = Path.Combine(folder, BackupManifest.FileName);
        var manifest = BackupManifest.TryParse(await File.ReadAllBytesAsync(path, Cancel))!;
        using var key = host.Services.GetRequiredService<BackupKeys>().Open(manifest.Id.Value, manifest.MasterKeyId, manifest.WrappedKey);
        var files = manifest.Files.Where(f => f.Role != (entry is null ? "database" : "storage")).ToList();
        if (entry is not null)
        {
            var name = BackupManifest.ArchiveFile("storage");
            using var output = new MemoryStream();
            await using (var encrypt = key.Encrypt(output, name))
            {
                if (type == TarEntryType.SparseFile)
                {
                    await encrypt.WriteAsync(SparseHeader(entry), Cancel);
                }
                else
                {
                    await using var writer = new TarWriter(encrypt, TarEntryFormat.Pax, leaveOpen: true);
                    var added = new PaxTarEntry(type, entry);
                    if (type == TarEntryType.SymbolicLink)
                    {
                        added.LinkName = "blob";
                    }

                    await writer.WriteEntryAsync(added, Cancel);
                }

                await encrypt.FinishAsync(Cancel);
            }

            await File.WriteAllBytesAsync(Path.Combine(folder, name), output.ToArray(), Cancel);
            files.Add(new ManifestFile(name, "storage", output.Length, Convert.ToHexStringLower(SHA256.HashData(output.ToArray()))));
        }

        await File.WriteAllBytesAsync(path, (manifest with { Files = files }).Sign(key), Cancel);
    }

    // The header of a GNU sparse file, which .NET neither writes nor reads.
    private static byte[] SparseHeader(string name)
    {
        var header = new byte[512];
        void Put(int at, string text) => System.Text.Encoding.ASCII.GetBytes(text).CopyTo(header, at);
        Put(0, name);
        Put(100, "0000644\0" + "0000000\0" + "0000000\0" + "00000000000\0" + "00000000000\0" + "        " + "S");
        Put(257, "ustar  \0");
        Put(148, Convert.ToString(header.Sum(b => b), 8).PadLeft(6, '0') + "\0 ");
        return header;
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

    private static HttpRequestMessage Rows(string key, string project, string table)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/v1/db/default/{table}");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        request.Headers.Add("Orvano-Project", project);
        return request;
    }

    // The test owner login is no superuser, unlike Compose's: give it what dropping and creating its database needs.
    private async Task MayRecreateDatabaseAsync(string owner)
    {
        var builder = new NpgsqlConnectionStringBuilder(owner);
        await ExecuteAsync(postgres.SuperuserConnectionString, $"ALTER ROLE \"{builder.Username}\" CREATEDB", Cancel);
        await ExecuteAsync(postgres.SuperuserConnectionString, $"ALTER DATABASE \"{builder.Database}\" OWNER TO \"{builder.Username}\"", Cancel);
        await ExecuteAsync(postgres.SuperuserConnectionString, $"GRANT pg_signal_backend TO \"{builder.Username}\"", Cancel);
    }
}
