using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Orvano.Modules.Storage;
using Orvano.Modules.Storage.Blobs;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Files;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>
/// The storage rules that need no database (spec 0041): bucket names, file names, MIME sniffing and the allow list,
/// the download's file name header, the blob key grammar, and the local blob store's limits and folder walls.
/// </summary>
public sealed class StorageUnitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "orvano-storage-unit-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Theory]
    [InlineData("avatars", true)]
    [InlineData("a", true)]
    [InlineData("0-files_2", true)]
    [InlineData("buckets", false)]
    [InlineData("Avatars", false)]
    [InlineData("-a", false)]
    [InlineData("_a", false)]
    [InlineData("a.b", false)]
    [InlineData("", false)]
    public void Bucket_names_are_lowercase_slugs_and_never_the_reserved_word(string name, bool ok) =>
        Assert.Equal(ok, BucketLimits.CheckName(name) is null);

    [Fact]
    public void A_bucket_name_is_at_most_63_characters() =>
        Assert.Equal((true, false), (BucketLimits.CheckName(new string('a', 63)) is null, BucketLimits.CheckName(new string('a', 64)) is null));

    [Fact]
    public void The_allow_list_is_deduplicated_sorted_and_checked()
    {
        Assert.Null(BucketLimits.CheckAllowedMimeTypes(["image/png", "image/*", "image/png", "application/pdf"], out var normalized));
        Assert.Equal(["application/pdf", "image/*", "image/png"], normalized);
        Assert.NotNull(BucketLimits.CheckAllowedMimeTypes(["*/*"], out _));
        Assert.NotNull(BucketLimits.CheckAllowedMimeTypes(["Image/PNG"], out _));
        Assert.NotNull(BucketLimits.CheckAllowedMimeTypes([null], out _));
        Assert.NotNull(BucketLimits.CheckAllowedMimeTypes([.. Enumerable.Range(0, 101).Select(i => $"image/x{i}")], out _));
    }

    [Theory]
    [InlineData("cat.png")]
    [InlineData("pets/cats/cat.png")]
    [InlineData("...")]
    [InlineData("a/..b/c")]
    [InlineData("%2e%2e/x")]
    [InlineData("résumé.pdf")]
    [InlineData("a b")]
    public void Plain_names_are_accepted(string name) => Assert.Null(FileNames.Check(name, "name", out _));

    [Theory]
    [InlineData("")]
    [InlineData("../x")]
    [InlineData("a/../b")]
    [InlineData("./a")]
    [InlineData("a/.")]
    [InlineData("..")]
    [InlineData("/a")]
    [InlineData("a/")]
    [InlineData("a//b")]
    [InlineData("a\\b")]
    [InlineData("a\0b")]
    [InlineData("a\nb")]
    [InlineData("a\u007Fb")]
    [InlineData("a\u0085b")]
    public void Names_that_could_walk_a_path_or_hide_characters_are_refused(string name) => Assert.NotNull(FileNames.Check(name, "name", out _));

    [Fact]
    public void A_name_is_nfc_normalized_and_measured_in_utf8_bytes()
    {
        Assert.Null(FileNames.Check("résumé", "name", out var normalized));
        Assert.Equal("résumé", normalized);
        Assert.Null(FileNames.Check(new string('a', 1024), "name", out _));
        Assert.NotNull(FileNames.Check(new string('a', 1025), "name", out _));
        Assert.NotNull(FileNames.Check(new string('é', 513), "name", out _));
    }

    [Theory]
    [InlineData("cat.png", "attachment; filename=\"cat.png\"; filename*=UTF-8''cat.png")]
    [InlineData("dir/a b.txt", "attachment; filename=\"a b.txt\"; filename*=UTF-8''a%20b.txt")]
    [InlineData("q\"u;o%te\\.txt", "attachment; filename=\"q_u_o_te_.txt\"; filename*=UTF-8''q%22u%3Bo%25te%5C.txt")]
    [InlineData("日本", "attachment; filename=\"__\"; filename*=UTF-8''%E6%97%A5%E6%9C%AC")]
    public void The_download_header_has_a_safe_ascii_name_and_an_rfc_5987_twin(string name, string header) =>
        Assert.Equal(header, FileNames.ContentDisposition(name));

    [Theory]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0 }, "application/pdf", "image/png")]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }, "text/html", "image/jpeg")]
    [InlineData(new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x31 }, "image/png", "application/pdf")]
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04 }, "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04 }, "image/png", "application/zip")]
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04 }, null, "application/zip")]
    [InlineData(new byte[] { 0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70, 0x69, 0x73, 0x6F, 0x6D }, "video/webm", "video/webm")]
    [InlineData(new byte[] { 0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70, 0x69, 0x73, 0x6F, 0x6D }, "application/zip", "video/mp4")]
    [InlineData(new byte[] { 0x3C, 0x68, 0x74, 0x6D, 0x6C, 0x3E }, "text/html", "text/html")]
    [InlineData(new byte[] { 1, 2, 3 }, null, "application/octet-stream")]
    public void An_exact_signature_wins_a_container_keeps_a_compatible_declared_type_and_text_is_not_sniffed(byte[] head, string? declared, string expected) =>
        Assert.Equal(expected, MimeTypes.Decide(head, declared));

    [Theory]
    [InlineData("image/png", "image/png")]
    [InlineData("Text/CSV; charset=utf-8", "text/csv")]
    [InlineData("image", null)]
    [InlineData("image/", null)]
    [InlineData("a b/c", null)]
    [InlineData(null, null)]
    public void A_declared_type_is_lowercased_without_parameters_or_dropped(string? header, string? expected) =>
        Assert.Equal(expected, MimeTypes.Declared(header));

    [Fact]
    public void The_allow_list_matches_exactly_or_by_top_level_type()
    {
        Assert.True(MimeTypes.IsAllowed("image/png", []));
        Assert.True(MimeTypes.IsAllowed("image/png", ["image/*"]));
        Assert.True(MimeTypes.IsAllowed("application/pdf", ["image/*", "application/pdf"]));
        Assert.False(MimeTypes.IsAllowed("application/pdf", ["image/*"]));
        Assert.False(MimeTypes.IsAllowed("image/png", ["image/jpeg"]));
        Assert.False(MimeTypes.IsAllowed("imagex/png", ["image/*"]));
    }

    [Fact]
    public void A_blob_key_is_built_from_ids_and_round_trips_and_nothing_else_parses()
    {
        var key = new BlobKey(ProjectId.New(), BucketId.New(), Guid.CreateVersion7());
        var blob = key.BlobId.ToString("N");
        Assert.Equal($"projects/{key.ProjectId}/{key.BucketId}/{blob[^2..]}/{blob}", key.Path);
        Assert.True(BlobKey.TryParse(key.Path, out var parsed));
        Assert.Equal(key, parsed);

        foreach (var bad in new[]
        {
            key.Path.Replace(blob[^2..] + "/", (blob[^2..] == "00" ? "01" : "00") + "/", StringComparison.Ordinal),
            $"projects/{key.ProjectId}/{key.BucketId}/../{blob}",
            "projects/../../etc/passwd",
            "/" + key.Path,
            key.Path + "/x",
            key.Path.ToUpperInvariant(),
        })
        {
            Assert.False(BlobKey.TryParse(bad, out _), bad);
        }
    }

    [Fact]
    public async Task The_local_store_stages_hashes_commits_reads_and_deletes()
    {
        var store = Store();
        var bytes = RandomNumberGenerator.GetBytes(3000);
        var staged = await store.StageAsync(new MemoryStream(bytes), 3000, TestContext.Current.CancellationToken);
        Assert.Equal(3000, staged.Size);
        Assert.Equal(SHA256.HashData(bytes), staged.Sha256);
        Assert.Equal(bytes.AsSpan(0, MimeSniffer.HeadLength).ToArray(), staged.Head);

        var key = new BlobKey(ProjectId.New(), BucketId.New(), Guid.CreateVersion7());
        await store.CommitAsync(staged, key, TestContext.Current.CancellationToken);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "tmp")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_root, key.Path)));
        }

        await using (var read = await store.OpenReadAsync(key, TestContext.Current.CancellationToken))
        {
            Assert.NotNull(read);
            using var copy = new MemoryStream();
            await read.CopyToAsync(copy, TestContext.Current.CancellationToken);
            Assert.Equal(bytes, copy.ToArray());
        }

        await store.DeleteAsync(key, TestContext.Current.CancellationToken);
        Assert.Null(await store.OpenReadAsync(key, TestContext.Current.CancellationToken));
        await store.DeleteAsync(key, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_stream_past_the_limit_throws_and_leaves_no_staged_file()
    {
        var store = Store();

        await Assert.ThrowsAsync<BlobTooLargeException>(() => store.StageAsync(new MemoryStream(new byte[1001]), 1000, TestContext.Current.CancellationToken));

        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "tmp")));
        var exact = await store.StageAsync(new MemoryStream(new byte[1000]), 1000, TestContext.Current.CancellationToken);
        Assert.Equal(1000, exact.Size);
        await store.DiscardAsync(exact);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_root, "tmp")));
    }

    [Fact]
    public async Task Deleting_a_bucket_prefix_removes_only_that_bucket()
    {
        var store = Store();
        var project = ProjectId.New();
        var (gone, kept) = (new BlobKey(project, BucketId.New(), Guid.CreateVersion7()), new BlobKey(project, BucketId.New(), Guid.CreateVersion7()));
        foreach (var key in new[] { gone, kept })
        {
            await store.CommitAsync(await store.StageAsync(new MemoryStream([1]), 10, TestContext.Current.CancellationToken), key, TestContext.Current.CancellationToken);
        }

        await store.DeletePrefixAsync(BucketPrefix.Of(gone.ProjectId, gone.BucketId), TestContext.Current.CancellationToken);

        Assert.Null(await store.OpenReadAsync(gone, TestContext.Current.CancellationToken));
        await using var still = await store.OpenReadAsync(kept, TestContext.Current.CancellationToken);
        Assert.NotNull(still);
    }

    private LocalBlobStore Store()
    {
        Directory.CreateDirectory(Path.Combine(_root, "tmp"));
        Directory.CreateDirectory(Path.Combine(_root, "projects"));
        return new LocalBlobStore(Options.Create(new StorageOptions { RootPath = _root }));
    }
}
