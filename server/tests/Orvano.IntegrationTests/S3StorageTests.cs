using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Amazon.S3.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Modules.Storage.Blobs;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.StorageTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// The S3 store of spec 0047 against a real S3 server (the Versity gateway in <see cref="S3TestServer"/>): these tests
/// set <c>Storage:Backend</c> themselves, so they run in every test run, whatever <c>ORVANO_TEST_STORAGE</c> says.
/// </summary>
public sealed class S3StorageTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_file_lands_in_the_bucket_under_its_key_and_downloads_with_ranges_and_meters()
    {
        var measurements = new List<(string Operation, string Outcome)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "orvano.storage.s3.requests")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? operation = null, outcome = null;
            foreach (var tag in tags)
            {
                operation = tag.Key == "operation" ? tag.Value as string : operation;
                outcome = tag.Key == "outcome" ? tag.Value as string : outcome;
            }

            lock (measurements)
            {
                measurements.Add((operation ?? "", outcome ?? ""));
            }
        });
        listener.Start();

        var (host, bucket, admin) = await StartOnS3Async();
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);

        var file = await client.UploadAsync(key, project, Png);
        var id = file.GetProperty("id").GetString()!;
        var blob = Assert.Single(await S3TestServer.KeysAsync(bucket, "projects/"));
        Assert.StartsWith($"projects/{project}/", blob, StringComparison.Ordinal);
        Assert.Equal(Png, await S3TestServer.ReadAsync(bucket, blob));
        Assert.Empty(host.LocalBlobs());
        Assert.Empty(host.Staged());

        var download = await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content", key, project), Cancel);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(Png, await download.Content.ReadAsByteArrayAsync(Cancel));
        Assert.Equal($"\"{Sha256(Png)}\"", download.Headers.ETag?.ToString());

        var ranged = Files(HttpMethod.Get, $"photos/files/{id}/content", key, project);
        ranged.Headers.Range = new RangeHeaderValue(10, 19);
        var part = await client.SendAsync(ranged, Cancel);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(Png[10..20], await part.Content.ReadAsByteArrayAsync(Cancel));

        // An object deleted behind Orvano's back answers 503, as a missing file on disk does (AC-7).
        await S3TestServer.DeleteAsync(bucket, blob);
        await ProblemAsync(await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{id}/content", key, project), Cancel),
            HttpStatusCode.ServiceUnavailable, "storage.unavailable");

        listener.RecordObservableInstruments();
        lock (measurements)
        {
            Assert.Contains(("put", "ok"), measurements);
            Assert.Contains(("head", "ok"), measurements);
            Assert.Contains(("get", "ok"), measurements);
            Assert.Contains(("head", "not_found"), measurements);
        }
    }

    [Fact]
    public async Task A_large_file_goes_up_in_parts_with_the_same_bytes()
    {
        var (host, bucket, admin) = await StartOnS3Async();
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var store = host.Services.GetRequiredService<S3BlobStore>();
        store.SinglePutLimit = 1024 * 1024;
        store.MinPartSize = 5 * 1024 * 1024;
        var bytes = RandomNumberGenerator.GetBytes(12 * 1024 * 1024 + 17);

        var file = await client.UploadAsync(key, project, bytes, "data.bin", "application/octet-stream");

        Assert.Equal(Sha256(bytes), file.GetProperty("sha256").GetString());
        var blob = Assert.Single(await S3TestServer.KeysAsync(bucket, "projects/"));
        Assert.Equal(bytes, await S3TestServer.ReadAsync(bucket, blob));
        using var s3 = await S3TestServer.ClientAsync();
        Assert.Empty((await s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = bucket }, Cancel)).MultipartUploads ?? []);
        var download = await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{file.GetProperty("id").GetString()}/content", key, project), Cancel);
        Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync(Cancel));
    }

    [Fact]
    public async Task Without_sha256_checksums_a_file_goes_up_with_its_md5()
    {
        var (host, bucket, admin) = await StartOnS3Async(new Dictionary<string, string> { ["Storage:S3:Sha256Checksums"] = "false" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);

        await client.UploadAsync(key, project, Png);

        Assert.Equal(Png, await S3TestServer.ReadAsync(bucket, Assert.Single(await S3TestServer.KeysAsync(bucket, "projects/"))));
    }

    [Fact]
    public async Task The_store_refuses_bytes_that_differ_from_the_checked_ones()
    {
        var (host, bucket, _) = await StartOnS3Async();
        await using var _h = host;
        var store = host.Services.GetRequiredService<S3BlobStore>();
        var local = host.Services.GetRequiredService<LocalBlobStore>();
        var staged = await store.StageAsync(new MemoryStream(Png), 1024, Cancel);
        var path = local.StagedPath(staged);
        var tampered = await File.ReadAllBytesAsync(path, Cancel);
        tampered[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(path, tampered, Cancel);

        await Assert.ThrowsAsync<BlobStoreUnavailableException>(() => store.CommitAsync(staged, NewKey(), Cancel));

        Assert.Empty(await S3TestServer.KeysAsync(bucket, "projects/"));
        Assert.Contains("error code BadDigest", host.Logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_resumable_upload_keeps_its_part_on_disk_until_the_finish_sends_it_and_survives_a_failed_send()
    {
        var (host, bucket, admin) = await StartOnS3Async();
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var bytes = UploadTestSupport.Bytes(1500);

        var (location, _) = await client.CreateUploadAsync(key, project, bytes.Length);
        using (await client.SendAllAsync(location, key, project, bytes[..1000], 500))
        {
        }

        Assert.Single(host.LocalBlobs());
        Assert.Empty(await S3TestServer.KeysAsync(bucket, "projects/"));

        // The store goes away before the last chunk: the finish's send fails, the part stays and the upload waits one byte short.
        using var s3 = await S3TestServer.ClientAsync();
        await s3.DeleteObjectAsync(bucket, "orvano-store.json", Cancel);
        await s3.DeleteBucketAsync(bucket, Cancel);
        await ProblemAsync(await client.SendAsync(UploadTestSupport.Append(location, key, project, 1000, bytes[1000..]), Cancel),
            HttpStatusCode.ServiceUnavailable, "storage.unavailable");
        Assert.Equal(bytes.Length - 1, await client.OffsetAsync(location, key, project));
        Assert.Single(host.LocalBlobs());

        await S3TestServer.CreateBucketAsync(bucket);
        using var last = await client.SendAllAsync(location, key, project, bytes, 500, from: bytes.Length - 1);

        var blob = Assert.Single(await S3TestServer.KeysAsync(bucket, "projects/"));
        Assert.Equal(bytes, await S3TestServer.ReadAsync(bucket, blob));
        Assert.Empty(host.LocalBlobs());
        var download = await client.SendAsync(Files(HttpMethod.Get, $"photos/files/{UploadTestSupport.HeaderOf(last, "Orvano-File-Id")}/content", key, project), Cancel);
        Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync(Cancel));
    }

    [Fact]
    public async Task A_prefix_delete_empties_the_bucket_folder_in_pages_with_its_multipart_uploads_and_local_parts()
    {
        var (host, bucket, _) = await StartOnS3Async();
        await using var _h = host;
        var store = host.Services.GetRequiredService<S3BlobStore>();
        store.PageSize = 3;
        var project = ProjectId.From(Guid.CreateVersion7());
        var gone = BucketId.From(Guid.CreateVersion7());
        var kept = BucketId.From(Guid.CreateVersion7());
        for (var i = 0; i < 7; i++)
        {
            await CommitAsync(store, new BlobKey(project, gone, Guid.CreateVersion7()));
        }

        var keptKey = new BlobKey(project, kept, Guid.CreateVersion7());
        await CommitAsync(store, keptKey);
        using var s3 = await S3TestServer.ClientAsync();
        await s3.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest { BucketName = bucket, Key = new BlobKey(project, gone, Guid.CreateVersion7()).Path }, Cancel);
        var part = new UploadKey(project, gone, UploadId.From(Guid.CreateVersion7()));
        await store.AppendAsync(part, 0, new MemoryStream(Png), Png.Length, Cancel);
        Assert.Contains(BucketPrefix.Of(project).Path, await ProjectsAsync(store));

        await store.DeletePrefixAsync(BucketPrefix.Of(project, gone), Cancel);

        Assert.Equal([keptKey.Path], await S3TestServer.KeysAsync(bucket, "projects/"));
        Assert.Empty((await s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = bucket }, Cancel)).MultipartUploads ?? []);
        Assert.Null(await store.HashAsync(part, Cancel));
    }

    [Fact]
    public async Task The_sweep_lists_by_written_time_and_aborts_only_stale_multipart_uploads()
    {
        var (host, bucket, _) = await StartOnS3Async();
        await using var _h = host;
        var store = host.Services.GetRequiredService<S3BlobStore>();
        var project = ProjectId.From(Guid.CreateVersion7());
        var key = new BlobKey(project, BucketId.From(Guid.CreateVersion7()), Guid.CreateVersion7());
        await CommitAsync(store, key);
        await S3TestServer.WriteAsync(bucket, $"projects/{project}/not-a-key", [1]);
        using var s3 = await S3TestServer.ClientAsync();
        await s3.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest { BucketName = bucket, Key = key.Path + "0" }, Cancel);
        var now = DateTimeOffset.UtcNow;

        var listed = new List<(BlobKey Key, DateTimeOffset WrittenAt)>();
        await foreach (var entry in store.ListAsync(BucketPrefix.Of(project), Cancel))
        {
            listed.Add(entry);
        }

        var (only, writtenAt) = Assert.Single(listed);
        Assert.Equal(key, only);
        Assert.InRange(writtenAt, now.AddMinutes(-5), now.AddMinutes(5));

        Assert.Equal(0, await store.DeleteStaleStagedAsync(now.AddDays(-1), Cancel));
        Assert.Single((await s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = bucket }, Cancel)).MultipartUploads ?? []);
        Assert.Equal(1, await store.DeleteStaleStagedAsync(now.AddMinutes(5), Cancel));
        Assert.Empty((await s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = bucket }, Cancel)).MultipartUploads ?? []);
    }

    [Theory]
    [InlineData("Storage:S3:Bucket", "Bad_Bucket", "Storage:S3:Bucket")]
    [InlineData("Storage:S3:ServiceUrl", "https://user:hidden-pass@s3.example.com", "Storage:S3:ServiceUrl")]
    [InlineData("Storage:S3:ServiceUrl", "http://s3.internal.example", "Storage:S3:AllowHttp")]
    [InlineData("Storage:S3:SecretAccessKey", "a-secret-that-stays-hidden", "Storage:S3:AccessKeyId")]
    [InlineData("Storage:Backend", "ftp", "Storage:Backend")]
    public async Task A_bad_s3_setting_stops_startup_naming_it_and_never_its_secret(string setting, string value, string named)
    {
        var settings = new Dictionary<string, string>
        {
            ["Storage:Backend"] = "s3",
            ["Storage:S3:ServiceUrl"] = "https://s3.example.com",
            ["Storage:S3:Bucket"] = "orvano-files",
            ["Storage:S3:AccessKeyId"] = "",
            ["Storage:S3:SecretAccessKey"] = "",
            [setting] = value,
        };
        await using var factory = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: settings);

        var failure = factory.StartupValidationFailure();

        Assert.NotNull(failure);
        Assert.Contains(named, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden", failure.Message + factory.Logs.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_local_backend_ignores_a_broken_s3_section()
    {
        await using var factory = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string>
        {
            ["Storage:Backend"] = "local",
            ["Storage:S3:Bucket"] = "Not A Bucket",
            ["Storage:S3:ServiceUrl"] = "ftp://nowhere",
        });

        Assert.Null(factory.StartupValidationFailure());
    }

    [Theory]
    [InlineData("secret", "403")]
    [InlineData("bucket", "NoSuchBucket")]
    [InlineData("endpoint", "no HTTP status")]
    public async Task A_store_that_fails_its_probe_stops_startup_naming_the_bucket_and_the_error_never_the_secret(string broken, string expected)
    {
        var bucket = "orvano-t-" + Guid.NewGuid().ToString("N")[..20];
        if (broken != "bucket")
        {
            await S3TestServer.CreateBucketAsync(bucket);
        }

        var settings = await S3TestServer.SettingsAsync(bucket);
        if (broken == "secret")
        {
            settings["Storage:S3:SecretAccessKey"] = "wrong-secret-never-logged";
        }
        else if (broken == "endpoint")
        {
            settings["Storage:S3:ServiceUrl"] = "http://127.0.0.1:1";
        }

        await using var factory = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: settings,
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(new JumpingClock())));
        AuditCoverage.Skip(factory, "the host never becomes ready");

        await factory.WaitForStopAsync(Cancel);

        Assert.False(factory.Readiness.IsReady);
        var logs = factory.Logs.AllText;
        Assert.Contains($"the S3 bucket {bucket}", logs, StringComparison.Ordinal);
        Assert.Contains(expected, logs, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong-secret-never-logged", logs, StringComparison.Ordinal);
        Assert.DoesNotContain(S3TestServer.SecretKey, logs, StringComparison.Ordinal);
        Assert.DoesNotContain("Postgres is not reachable", logs, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_store_that_stops_answering_ends_the_probe_when_its_minute_is_over(bool takesThePut)
    {
        await using var store = new SilentStore(takesThePut);
        var settings = await S3TestServer.SettingsAsync("orvano-silent");
        settings["Storage:S3:ServiceUrl"] = store.Url;
        await using var factory = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: settings,
            configureServices: services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(new ShortMinute())));
        AuditCoverage.Skip(factory, "the host never becomes ready");

        await factory.WaitForStopAsync(Cancel);

        Assert.False(factory.Readiness.IsReady);
        Assert.Equal(takesThePut ? ["PUT", "GET", "DELETE"] : ["PUT"], store.Methods);
        Assert.Contains("Orvano cannot use the S3 bucket orvano-silent", factory.Logs.AllText, StringComparison.Ordinal);
        Assert.Contains("(Timeout)", factory.Logs.AllText, StringComparison.Ordinal);
    }

    private async Task<(OrvanoAppFactory Host, string Bucket, TestSession Admin)> StartOnS3Async(IReadOnlyDictionary<string, string>? more = null)
    {
        var bucket = "orvano-t-" + Guid.NewGuid().ToString("N")[..20];
        await S3TestServer.CreateBucketAsync(bucket);
        var settings = await S3TestServer.SettingsAsync(bucket);
        foreach (var (key, value) in more ?? new Dictionary<string, string>())
        {
            settings[key] = value;
        }

        var (host, _, admin) = await UserTestSupport.StartWithUsersAsync(postgres, Cancel, settings);
        return (host, bucket, admin);
    }

    private static async Task CommitAsync(S3BlobStore store, BlobKey key)
    {
        var staged = await store.StageAsync(new MemoryStream(Png), 1024, Cancel);
        await store.CommitAsync(staged, key, Cancel);
    }

    private static async Task<List<string>> ProjectsAsync(S3BlobStore store)
    {
        var projects = new List<string>();
        await foreach (var prefix in store.ListProjectsAsync(Cancel))
        {
            projects.Add(prefix.Path);
        }

        return projects;
    }

    private static BlobKey NewKey() => new(ProjectId.From(Guid.CreateVersion7()), BucketId.From(Guid.CreateVersion7()), Guid.CreateVersion7());

    /// <summary>A clock whose timestamps jump a minute on every read, so the probe's retry window ends after one try.</summary>
    private sealed class JumpingClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Add(ref _ticks, TimeSpan.FromSeconds(61).Ticks);
    }

    /// <summary>A clock whose timers of a minute end after a second.</summary>
    private sealed class ShortMinute : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, dueTime == StoreCheck.ProbeWindow ? TimeSpan.FromSeconds(1) : dueTime, period);
    }

    /// <summary>A store that takes every request and answers none, or only the <c>PUT</c>.</summary>
    private sealed class SilentStore : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly ConcurrentQueue<string> _methods = new();
        private readonly bool _takesThePut;
        private readonly Task _accepting;

        public SilentStore(bool takesThePut)
        {
            _takesThePut = takesThePut;
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _accepting = AcceptAsync();
        }

        public string Url { get; }

        /// <summary>The method of every request that arrived, in order.</summary>
        public string[] Methods => [.. _methods];

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _accepting;
            _listener.Dispose();
            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            var connections = new List<Task>();
            try
            {
                while (true)
                {
                    connections.Add(AnswerAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
                }
            }
            catch (OperationCanceledException)
            {
                await Task.WhenAll(connections);
            }
        }

        private async Task AnswerAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.Latin1);
                while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } request)
                {
                    var method = request.Split(' ')[0];
                    _methods.Enqueue(method);
                    var (length, waits) = (0, false);
                    while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } header)
                    {
                        length = header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) ? int.Parse(header[15..], CultureInfo.InvariantCulture) : length;
                        waits |= header.StartsWith("Expect:", StringComparison.OrdinalIgnoreCase);
                    }

                    if (!_takesThePut || method != "PUT")
                    {
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                    }

                    if (waits)
                    {
                        await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), _stop.Token);
                    }

                    await reader.ReadBlockAsync(new char[length], _stop.Token);
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nETag: \"x\"\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), _stop.Token);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException)
            {
                // The test ended, or the client hung up.
            }
        }
    }
}
