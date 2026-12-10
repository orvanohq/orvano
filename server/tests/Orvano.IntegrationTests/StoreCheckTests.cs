using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Database;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The startup safety checks of spec 0047: the store marker that ties an S3 bucket to one database (AC-9) and the
/// sample check that refuses a store missing the newest files' bytes (AC-10), on both backends. Each test names its
/// backend, so it runs the same whatever <c>ORVANO_TEST_STORAGE</c> says.
/// </summary>
public sealed class StoreCheckTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_fresh_bucket_gets_the_marker_once_and_a_second_database_is_refused()
    {
        var bucket = await NewBucketAsync();
        string owner;
        Guid identity;
        {
            var (host, first, _) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel, await S3TestServer.SettingsAsync(bucket));
            await using var _h = host;
            owner = first;
            identity = await ScalarAsync<Guid>(owner, "SELECT id FROM storage.store_identity", Cancel);
        }

        var marker = JsonDocument.Parse(Encoding.UTF8.GetString((await S3TestServer.ReadAsync(bucket, "orvano-store.json"))!)).RootElement;
        Assert.Equal(1, marker.GetProperty("orvano_store").GetInt32());
        Assert.Equal(identity, marker.GetProperty("id").GetGuid());

        // The same database starts again on its own bucket, and the marker stays as it was.
        await using (var again = await PipelineTestHost.Create(owner, settings: await S3TestServer.SettingsAsync(bucket)).StartAsync(Cancel))
        {
            Assert.Equal(identity, await ScalarAsync<Guid>(owner, "SELECT id FROM storage.store_identity", Cancel));
        }

        await using var other = PipelineTestHost.Create(await postgres.CreateDatabaseAsync(), settings: await S3TestServer.SettingsAsync(bucket));
        AuditCoverage.Skip(other, "the host never becomes ready");
        await other.WaitForStopAsync(Cancel);

        Assert.False(other.Readiness.IsReady);
        Assert.Contains($"The S3 bucket {bucket}", other.Logs.AllText, StringComparison.Ordinal);
        Assert.Contains("belongs to another Orvano database", other.Logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_bucket_holding_something_else_at_the_marker_key_is_refused()
    {
        var bucket = await NewBucketAsync();
        await S3TestServer.WriteAsync(bucket, "orvano-store.json", Encoding.UTF8.GetBytes("<html>not ours</html>"));
        await using var host = PipelineTestHost.Create(await postgres.CreateDatabaseAsync(), settings: await S3TestServer.SettingsAsync(bucket));
        AuditCoverage.Skip(host, "the host never becomes ready");

        await host.WaitForStopAsync(Cancel);

        Assert.False(host.Readiness.IsReady);
        Assert.Contains("is not an Orvano store marker", host.Logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_database_with_files_refuses_an_empty_bucket_unless_files_may_be_missing()
    {
        var full = await NewBucketAsync();
        string owner;
        {
            var (host, first, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel, await S3TestServer.SettingsAsync(full));
            await using var _h = host;
            owner = first;
            using var client = host.Client();
            var (project, key) = await client.StorageProjectAsync(admin);
            await client.UploadAsync(key, project, Png);
        }

        var empty = await NewBucketAsync();
        await using (var refused = PipelineTestHost.Create(owner, settings: Checked(await S3TestServer.SettingsAsync(empty))))
        {
            AuditCoverage.Skip(refused, "the host never becomes ready");
            await refused.WaitForStopAsync(Cancel);

            Assert.False(refused.Readiness.IsReady);
            var logs = refused.Logs.AllText;
            Assert.Contains($"are not in the S3 bucket {empty}", logs, StringComparison.Ordinal);
            Assert.Contains("Storage:Backend is s3", logs, StringComparison.Ordinal);
            Assert.Contains("Storage:AllowMissingFiles", logs, StringComparison.Ordinal);
            Assert.Contains("/docs/storage/s3/", logs, StringComparison.Ordinal);
            Assert.Null(await S3TestServer.ReadAsync(empty, "orvano-store.json"));
        }

        // The bucket that holds the bytes passes the check; the empty one passes only when files may be missing.
        await using (var back = await PipelineTestHost.Create(owner, settings: Checked(await S3TestServer.SettingsAsync(full))).StartAsync(Cancel))
        {
            Assert.True(back.Readiness.IsReady);
        }

        var allowed = await S3TestServer.SettingsAsync(empty);
        allowed["Storage:AllowMissingFiles"] = "true";
        await using var started = await PipelineTestHost.Create(owner, settings: allowed).StartAsync(Cancel);
        Assert.NotNull(await S3TestServer.ReadAsync(empty, "orvano-store.json"));
    }

    [Fact]
    public async Task On_disk_a_database_with_files_refuses_an_empty_root_path()
    {
        var full = Path.Combine(Path.GetTempPath(), "orvano-storage-tests", Guid.NewGuid().ToString("N"));
        var empty = Path.Combine(Path.GetTempPath(), "orvano-storage-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string owner;
            {
                var (host, first, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel,
                    new Dictionary<string, string> { ["Storage:Backend"] = "local", ["Storage:RootPath"] = full });
                await using var _h = host;
                owner = first;
                using var client = host.Client();
                var (project, key) = await client.StorageProjectAsync(admin);
                await client.UploadAsync(key, project, Png);
            }

            await using (var refused = PipelineTestHost.Create(owner, settings: Checked(new() { ["Storage:Backend"] = "local", ["Storage:RootPath"] = empty })))
            {
                AuditCoverage.Skip(refused, "the host never becomes ready");
                await refused.WaitForStopAsync(Cancel);

                Assert.False(refused.Readiness.IsReady);
                Assert.Contains($"are not in the folder {empty} (Storage:RootPath)", refused.Logs.AllText, StringComparison.Ordinal);
                Assert.Contains("Storage:Backend is local", refused.Logs.AllText, StringComparison.Ordinal);
            }

            await using var back = await PipelineTestHost.Create(owner, settings: Checked(new() { ["Storage:Backend"] = "local", ["Storage:RootPath"] = full })).StartAsync(Cancel);
            Assert.True(back.Readiness.IsReady);
        }
        finally
        {
            foreach (var root in new[] { full, empty })
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        }
    }

    [Fact]
    public async Task Only_the_app_login_runs_recent_blobs_and_it_cannot_change_the_identity()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var host = await PipelineTestHost.Create(owner, settings: new Dictionary<string, string> { ["Storage:Backend"] = "local" }).StartAsync(Cancel);
        var app = host.Services.GetRequiredService<DatabaseLogins>().AppUser;

        Assert.False(await ScalarAsync<bool>(owner, "SELECT has_function_privilege('public', 'storage.recent_blobs(integer)', 'EXECUTE')", Cancel));
        Assert.True(await ScalarAsync<bool>(owner, "SELECT has_function_privilege($1, 'storage.recent_blobs(integer)', 'EXECUTE')", Cancel, app));
        Assert.False(await ScalarAsync<bool>(owner, "SELECT has_table_privilege($1, 'storage.store_identity', 'UPDATE')", Cancel, app));
        Assert.False(await ScalarAsync<bool>(owner, "SELECT has_table_privilege($1, 'storage.store_identity', 'DELETE')", Cancel, app));
    }

    private static async Task<string> NewBucketAsync()
    {
        var bucket = "orvano-t-" + Guid.NewGuid().ToString("N")[..20];
        await S3TestServer.CreateBucketAsync(bucket);
        return bucket;
    }

    // The sample check is on: test hosts turn it off unless the test sets it.
    private static Dictionary<string, string> Checked(Dictionary<string, string> settings)
    {
        settings["Storage:AllowMissingFiles"] = "false";
        return settings;
    }
}
