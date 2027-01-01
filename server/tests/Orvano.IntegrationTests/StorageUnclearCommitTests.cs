using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Storage.Cleanup;
using Orvano.Modules.Storage.Uploads;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UploadTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0041, AC-15 and spec 0045, AC-8: a commit that fails with no answer from Postgres may have gone through, so the
/// new bytes stay until the sweep has asked the rows; a commit Postgres refused leaves none.
/// </summary>
[Trait("Storage", "blobs")] // runs again on S3 in CI (spec 0047)
public sealed class StorageUnclearCommitTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly byte[] Other = [.. Png, 9, 9, 9];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_upload_whose_commit_gets_no_answer_keeps_its_bytes_until_the_sweep_asks_the_rows(bool commits)
    {
        await using var run = await StartAsync();
        run.Breaker.Arm("INSERT INTO storage.files", commits);

        using var response = await run.Client.SendAsync(Files(HttpMethod.Post, "photos/files", run.Key, run.Project, content: Form(Png)), Cancel);

        Assert.Equal(1, run.Breaker.Broken);
        Assert.False(response.IsSuccessStatusCode);
        Assert.Single(run.Host.Blobs());
        Assert.Empty(run.Host.Staged());
        await run.SweepAsync();
        if (commits)
        {
            Assert.Equal(Png, await run.DownloadAsync(await run.OnlyFileAsync()));
        }
        else
        {
            Assert.Equal(0L, await ScalarAsync<long>(run.Owner, "SELECT count(*) FROM storage.files", Cancel));
            Assert.Empty(run.Host.Blobs());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_replace_whose_commit_gets_no_answer_leaves_a_file_with_its_bytes(bool commits)
    {
        await using var run = await StartAsync();
        var file = (await run.Client.UploadAsync(run.Key, run.Project, Png)).GetProperty("id").GetString()!;
        run.Breaker.Arm("UPDATE storage.files", commits);

        using var response = await run.Client.SendAsync(Files(HttpMethod.Post, $"photos/files/{file}/content", run.Key, run.Project, content: Form(Other)), Cancel);

        Assert.Equal(1, run.Breaker.Broken);
        Assert.False(response.IsSuccessStatusCode);
        await run.Host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(commits ? Other : Png, await run.DownloadAsync(file));
        await run.SweepAsync();
        Assert.Single(run.Host.Blobs());
        Assert.Equal(commits ? Other : Png, await run.DownloadAsync(file));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_resumable_finish_whose_commit_gets_no_answer_is_a_file_or_takes_its_last_byte_again(bool commits)
    {
        await using var run = await StartAsync();
        var bytes = Bytes(1000);
        var (location, _) = await run.Client.CreateUploadAsync(run.Key, run.Project, bytes.Length);
        run.Breaker.Arm("INSERT INTO storage.files", commits);

        await ProblemAsync(await run.Client.SendAsync(Append(location, run.Key, run.Project, 0, bytes), Cancel), HttpStatusCode.ServiceUnavailable, "storage.unavailable");

        Assert.Equal(1, run.Breaker.Broken);
        Assert.Equal(commits ? bytes.Length : bytes.Length - 1, await run.Client.OffsetAsync(location, run.Key, run.Project));
        using var again = await run.Client.SendAsync(Append(location, run.Key, run.Project, bytes.Length - 1, bytes[^1..]), Cancel);
        if (commits)
        {
            await ProblemAsync(again, HttpStatusCode.Conflict, "storage.upload_finished");
        }
        else
        {
            Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
        }

        Assert.Single(run.Host.Files());
        await run.SweepAsync();
        Assert.Single(run.Host.Files());
        Assert.Equal(bytes, await run.DownloadAsync(await run.OnlyFileAsync()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_resumable_finish_keeps_its_bytes_while_the_database_cannot_be_asked(bool commits)
    {
        await using var run = await StartAsync();
        var bytes = Bytes(1000);
        var (location, _) = await run.Client.CreateUploadAsync(run.Key, run.Project, bytes.Length);
        run.Breaker.Arm("INSERT INTO storage.files", commits, staysDown: true);

        using (var response = await run.Client.SendAsync(Append(location, run.Key, run.Project, 0, bytes), Cancel))
        {
            Assert.False(response.IsSuccessStatusCode);
        }

        Assert.Equal(1, run.Breaker.Broken);
        Assert.Single(run.Host.Files());

        // The database is back, and the lease the finish could not release has lapsed.
        run.Breaker.Restore();
        run.Host.Services.GetRequiredService<NpgsqlDataSource>().Clear();
        run.Clock.Advance(UploadStore.LeaseLifetime);
        if (!commits)
        {
            Assert.Equal(bytes.Length - 1, await run.Client.OffsetAsync(location, run.Key, run.Project));
            using var again = await run.Client.SendAsync(Append(location, run.Key, run.Project, bytes.Length - 1, bytes[^1..]), Cancel);
            if (run.Host.S3Bucket is null)
            {
                // On disk the part was moved under the file's key, so the client starts over (spec 0045, AC-12).
                await ProblemAsync(again, HttpStatusCode.NotFound, "storage.upload_not_found");
                (location, _) = await run.Client.CreateUploadAsync(run.Key, run.Project, bytes.Length);
                using var whole = await run.Client.SendAllAsync(location, run.Key, run.Project, bytes, 1000);
            }
            else
            {
                Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
            }
        }

        Assert.Equal(bytes.Length, await run.Client.OffsetAsync(location, run.Key, run.Project));
        await run.SweepAsync();
        Assert.Single(run.Host.Files());
        Assert.Equal(bytes, await run.DownloadAsync(await run.OnlyFileAsync()));
    }

    [Fact]
    public async Task A_commit_that_postgres_refuses_leaves_no_bytes()
    {
        await using var run = await StartAsync();
        await ExecuteAsync(run.Owner, """
            CREATE FUNCTION public.refuse_file() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused at commit'; END $$
            """, Cancel);
        await ExecuteAsync(run.Owner, """
            CREATE CONSTRAINT TRIGGER refuse_file AFTER INSERT ON storage.files DEFERRABLE INITIALLY DEFERRED
            FOR EACH ROW EXECUTE FUNCTION public.refuse_file()
            """, Cancel);
        var bytes = Bytes(1000);
        var (location, _) = await run.Client.CreateUploadAsync(run.Key, run.Project, bytes.Length);

        using var upload = await run.Client.SendAsync(Files(HttpMethod.Post, "photos/files", run.Key, run.Project, content: Form(Png)), Cancel);
        using var finish = await run.Client.SendAsync(Append(location, run.Key, run.Project, 0, bytes), Cancel);

        Assert.False(upload.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, finish.StatusCode);
        Assert.Empty(run.Host.Files());

        // The part is back, so the last byte is enough once Postgres takes it.
        await ExecuteAsync(run.Owner, "DROP TRIGGER refuse_file ON storage.files", Cancel);
        using var last = await run.Client.SendAsync(Append(location, run.Key, run.Project, bytes.Length - 1, bytes[^1..]), Cancel);
        Assert.Equal(HttpStatusCode.NoContent, last.StatusCode);
        Assert.Equal(bytes, await run.DownloadAsync(await run.OnlyFileAsync()));
    }

    private async Task<Run> StartAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var owner = await postgres.CreateDatabaseAsync();
        var breaker = new CommitBreaker(owner);
        var host = await PipelineTestHost.Create(breaker.ConnectionString, settings: Settings(), clock: clock, consumers: false).StartAsync(Cancel);
        var admin = await host.ClaimAsAdminAsync(Cancel);
        var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        return new Run(host, client, breaker, clock, owner, project, key);
    }

    private sealed record Run(OrvanoAppFactory Host, HttpClient Client, CommitBreaker Breaker, ManualClock Clock, string Owner, string Project, string Key) : IAsyncDisposable
    {
        public async Task SweepAsync()
        {
            Clock.Advance(TimeSpan.FromDays(2));
            await Host.EnqueueJobAsync(StorageJobs.Sweep, NoPayload.Value, Cancel);
            await Host.Jobs().RunJobsOnceAsync(Cancel);
        }

        public Task<string> OnlyFileAsync() => ScalarAsync<string>(Owner, "SELECT core.typeid('fil', id) FROM storage.files", Cancel)!;

        public async Task<byte[]> DownloadAsync(string file)
        {
            using var response = await Client.SendAsync(Files(HttpMethod.Get, $"photos/files/{file}/content", Key, Project), Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadAsByteArrayAsync(Cancel);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.DisposeAsync();
            await Breaker.DisposeAsync();
        }
    }
}
