using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Orvano.Modules.Storage;
using Orvano.Modules.Storage.Blobs;
using Orvano.Modules.Storage.Uploads;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>
/// The resumable upload rules that need no database (spec 0045): the tus header shapes, the upload key grammar
/// (AC-15) and the local blob store's appends, cut backs, hashes and moves.
/// </summary>
public sealed class UploadUnitTests : IDisposable
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "orvano-upload-unit-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData("0", true, 0L)]
    [InlineData("1", true, 1L)]
    [InlineData("9223372036854775807", true, long.MaxValue)]
    [InlineData("9223372036854775808", false, 0L)]
    [InlineData("12345678901234567890", false, 0L)]
    [InlineData("007", false, 0L)]
    [InlineData("-1", false, 0L)]
    [InlineData("+1", false, 0L)]
    [InlineData("1 2", false, 0L)]
    [InlineData("1e3", false, 0L)]
    [InlineData("", false, 0L)]
    public void Sizes_are_plain_digits_with_no_sign_or_leading_zero(string text, bool ok, long value)
    {
        Assert.Equal(ok, TusHeaders.TryParseSize(new StringValues(text), out var size));
        if (ok)
        {
            Assert.Equal(value, size);
        }
    }

    [Fact]
    public void A_missing_or_repeated_size_header_is_refused()
    {
        Assert.False(TusHeaders.TryParseSize(StringValues.Empty, out _));
        Assert.False(TusHeaders.TryParseSize(new StringValues(["1", "1"]), out _));
    }

    [Fact]
    public void Metadata_reads_pairs_keys_alone_and_unicode()
    {
        var header = $"filename {B64("cat 🐈.png")},filetype {B64("image/png")},is_confidential,relativePath {B64("a/b")}";
        Assert.True(TusHeaders.TryParseMetadata(new StringValues(header), out var metadata, out var reason), reason);
        Assert.Equal("cat 🐈.png", metadata["filename"]);
        Assert.Equal("image/png", metadata["filetype"]);
        Assert.Equal("", metadata["is_confidential"]);
        Assert.Equal("cat 🐈.png", TusHeaders.First(metadata, "name", "filename"));
        Assert.Null(TusHeaders.First(metadata, "name"));

        Assert.True(TusHeaders.TryParseMetadata(StringValues.Empty, out var none, out _));
        Assert.Empty(none);
    }

    [Theory]
    [InlineData("filename !!!")]
    [InlineData("file/name YQ==")]
    [InlineData("filename YQ==,filename Yg==")]
    [InlineData("filename YQ== extra")]
    [InlineData("filename ,")]
    [InlineData("filename /w==")]
    [InlineData(",")]
    public void Bad_metadata_is_refused_with_a_reason(string header)
    {
        Assert.False(TusHeaders.TryParseMetadata(new StringValues(header), out _, out var reason));
        Assert.False(string.IsNullOrEmpty(reason));
    }

    [Fact]
    public void Metadata_past_32_KiB_or_on_two_lines_is_refused()
    {
        var big = "filename " + B64(new string('a', 25_000));
        Assert.False(TusHeaders.TryParseMetadata(new StringValues(big), out _, out _));
        Assert.False(TusHeaders.TryParseMetadata(new StringValues(["filename YQ==", "filetype YQ=="]), out _, out _));
        Assert.False(TusHeaders.TryParseMetadata(new StringValues("k" + new string('k', 64) + " YQ=="), out _, out _));
    }

    [Fact]
    public void The_version_and_chunk_type_are_checked_exactly()
    {
        var request = new DefaultHttpContext().Request;
        Assert.False(TusHeaders.HasVersion(request));
        request.Headers["Tus-Resumable"] = "1.0.0";
        Assert.True(TusHeaders.HasVersion(request));
        request.Headers["Tus-Resumable"] = "1.0";
        Assert.False(TusHeaders.HasVersion(request));

        request.ContentType = "application/offset+octet-stream";
        Assert.True(TusHeaders.IsChunk(request));
        request.ContentType = "application/octet-stream";
        Assert.False(TusHeaders.IsChunk(request));
        Assert.Equal("Thu, 10 Dec 2026 12:00:00 GMT", TusHeaders.Expires(new DateTimeOffset(2026, 12, 10, 13, 0, 0, TimeSpan.FromHours(1))));
    }

    [Fact]
    public void Upload_keys_are_built_from_typed_ids_only_and_parse_back()
    {
        var key = new UploadKey(ProjectId.New(), BucketId.New(), UploadId.New());
        Assert.Matches("^projects/prj_[0-9a-z]{26}/bkt_[0-9a-z]{26}/uploads/[0-9a-f]{32}$", key.Path);
        Assert.True(UploadKey.TryParse(key.Path, out var parsed));
        Assert.Equal(key, parsed);

        foreach (var bad in new[]
        {
            key.Path + "/..", key.Path.Replace("/uploads/", "/uploads/../", StringComparison.Ordinal), "/" + key.Path, key.Path.ToUpperInvariant(),
            key.Path[..^1], key.Path.Replace("/uploads/", "/files/", StringComparison.Ordinal), "projects/../etc/passwd",
        })
        {
            Assert.False(UploadKey.TryParse(bad, out _), bad);
        }
    }

    [Fact]
    public async Task Appends_cut_back_to_the_offset_stop_over_the_limit_and_hash_the_whole_blob()
    {
        var store = Store();
        var key = new UploadKey(ProjectId.New(), BucketId.New(), UploadId.New());
        var bytes = RandomNumberGenerator.GetBytes(3000);

        Assert.Equal(AppendEnd.Missing, (await store.AppendAsync(key, 10, new MemoryStream(bytes), 100, Cancel)).End);

        var first = await store.AppendAsync(key, 0, new MemoryStream(bytes[..1000]), 3000, Cancel);
        Assert.Equal((1000L, AppendEnd.Completed), (first.Written, first.End));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_root, key.Path)));
        }

        // Bytes past the recorded offset (a crash) are cut away before the next append.
        await store.AppendAsync(key, 1000, new MemoryStream(RandomNumberGenerator.GetBytes(500)), 2000, Cancel);
        var again = await store.AppendAsync(key, 1000, new MemoryStream(bytes[1000..2000]), 2000, Cancel);
        Assert.Equal(1000, again.Written);

        // Over the limit: nothing of the chunk is kept.
        var over = await store.AppendAsync(key, 2000, new MemoryStream(RandomNumberGenerator.GetBytes(1001)), 1000, Cancel);
        Assert.Equal((0L, AppendEnd.OverLimit), (over.Written, over.End));
        Assert.Equal(2000, new FileInfo(Path.Combine(_root, key.Path)).Length);

        await store.AppendAsync(key, 2000, new MemoryStream(bytes[2000..]), 1000, Cancel);
        Assert.Equal(bytes[..512], await store.ReadHeadAsync(key, 512, Cancel));
        var digest = await store.HashAsync(key, Cancel);
        Assert.NotNull(digest);
        Assert.Equal(3000, digest.Size);
        Assert.Equal(SHA256.HashData(bytes), digest.Sha256);

        var fileKey = new BlobKey(key.ProjectId, key.BucketId, Guid.CreateVersion7());
        await store.CommitUploadAsync(key, fileKey, digest, Cancel);
        Assert.Null(await store.HashAsync(key, Cancel));
        await store.UncommitUploadAsync(fileKey, key, Cancel);
        Assert.Equal(3000, (await store.HashAsync(key, Cancel))!.Size);

        await store.DeleteUploadAsync(key, Cancel);
        Assert.Null(await store.HashAsync(key, Cancel));
        await store.DeleteUploadAsync(key, Cancel);
    }

    [Fact]
    public async Task A_source_that_ends_early_keeps_what_arrived()
    {
        var store = Store();
        var key = new UploadKey(ProjectId.New(), BucketId.New(), UploadId.New());
        var cut = await store.AppendAsync(key, 0, new FailingStream(RandomNumberGenerator.GetBytes(700)), 5000, Cancel);
        Assert.Equal((700L, AppendEnd.Interrupted), (cut.Written, cut.End));
        Assert.Equal(700, new FileInfo(Path.Combine(_root, key.Path)).Length);
    }

    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private LocalBlobStore Store()
    {
        Directory.CreateDirectory(Path.Combine(_root, "tmp"));
        Directory.CreateDirectory(Path.Combine(_root, "projects"));
        return new LocalBlobStore(Options.Create(new StorageOptions { RootPath = _root }));
    }

    /// <summary>Gives its bytes, then fails the way a dropped connection does.</summary>
    private sealed class FailingStream(byte[] bytes) : Stream
    {
        private int _at;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => _at; set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_at >= bytes.Length)
            {
                throw new IOException("The connection was reset.");
            }

            var n = Math.Min(count, bytes.Length - _at);
            Array.Copy(bytes, _at, buffer, offset, n);
            _at += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_at >= bytes.Length)
            {
                throw new IOException("The connection was reset.");
            }

            var n = Math.Min(buffer.Length, bytes.Length - _at);
            bytes.AsMemory(_at, n).CopyTo(buffer);
            _at += n;
            return ValueTask.FromResult(n);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
