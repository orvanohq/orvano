using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Options;
using Orvano.Modules.Sites;
using Orvano.Modules.Sites.Deployments;
using Orvano.Modules.Sites.Files;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests.Sites;

/// <summary>
/// Hostile and odd archives through <see cref="SiteArchive"/> (spec 0076, AC-5 and AC-7): every refusal is a
/// <see cref="SiteArchiveRefusedException"/> or <see cref="SiteArchiveTooLargeException"/>, no scratch file outlives the
/// call, and only the blobs a read keeps reach the site's folder.
/// </summary>
public sealed class SiteArchiveTests : IDisposable
{
    private static readonly ArchiveLimits Limits = new(MaxUploadBytes: 1024 * 1024, MaxSiteBytes: 256 * 1024, MaxFiles: 20, MaxStoredBytesPerProject: 1024 * 1024);
    private static readonly ProjectId Project = ProjectId.New();
    private static readonly SiteId Site = SiteId.New();

    private readonly string _root = Path.Combine(Path.GetTempPath(), "orvano-site-archive-tests", Guid.NewGuid().ToString("N"));
    private readonly SiteFiles _files;

    public SiteArchiveTests() => _files = new SiteFiles(Options.Create(new SitesOptions { RootPath = _root }));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static byte[] Zip(params (string Name, string Text)[] entries) => Zip(entries, null);

    private static byte[] Zip((string Name, string Text)[] entries, Action<ZipArchiveEntry>? each, CompressionLevel level = CompressionLevel.Optimal)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                var entry = zip.CreateEntry(name, level);
                each?.Invoke(entry);
                using var stream = entry.Open();
                stream.Write(Text(text));
            }
        }

        return memory.ToArray();
    }

    private static byte[] TarGz(Action<TarWriter> write, byte[]? trailer = null)
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            write(writer);
        }

        if (trailer is not null)
        {
            tar.Write(trailer);
        }

        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(tar.ToArray());
        }

        return output.ToArray();
    }

    private static PaxTarEntry File(string name, string text) => new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Text(text)) };

    // Sets the general purpose flag bits of every local and central header of a zip.
    private static byte[] PatchFlag(byte[] zip, ushort flag)
    {
        var bytes = zip.ToArray();
        for (var i = 0; i + 4 <= bytes.Length; i++)
        {
            var at = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i)) switch
            {
                0x04034b50 => 6,
                0x02014b50 => 8,
                _ => -1,
            };
            if (at >= 0)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i + at), (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i + at)) | flag));
            }
        }

        return bytes;
    }

    private SiteArchive New(IReadOnlySet<string>? known = null, long storedBefore = 0, ArchiveLimits? limits = null, bool dryRun = false) =>
        new(_files, Project, Site, known ?? new HashSet<string>(StringComparer.Ordinal), storedBefore, limits ?? Limits, dryRun);

    private async Task<(SiteArchive Archive, IReadOnlyList<ArchiveFile> Files)> ReadAsync(byte[] upload, SiteArchive? archive = null)
    {
        archive ??= New();
        var files = await archive.ReadAsync(new MemoryStream(upload), Cancel);
        Assert.Empty(TempFiles());
        return (archive, files);
    }

    private async Task<T> RefusedAsync<T>(byte[] upload, SiteArchive? archive = null)
        where T : Exception
    {
        archive ??= New();
        var error = await Assert.ThrowsAsync<T>(() => archive.ReadAsync(new MemoryStream(upload), Cancel));
        archive.DeleteFresh();
        Assert.Empty(TempFiles());
        Assert.Empty(Blobs());
        return error;
    }

    private string[] TempFiles() => Directory.Exists(_files.Temp) ? Directory.GetFiles(_files.Temp, "*", SearchOption.AllDirectories) : [];

    private string[] Blobs()
    {
        var folder = _files.BlobsFolder(Project, Site);
        return Directory.Exists(folder) ? Directory.GetFiles(folder, "*", SearchOption.AllDirectories) : [];
    }

    [Fact]
    public async Task A_zip_reads_in_ordinal_order_with_its_digests_and_writes_each_content_once()
    {
        var (archive, files) = await ReadAsync(Zip(("b.html", "same"), ("A.html", "same"), ("a.html", "other")));

        Assert.Equal("zip", archive.Format);
        Assert.Equal(["A.html", "a.html", "b.html"], files.Select(f => f.Path));
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Text("same"))), Convert.ToHexStringLower(files[0].Sha256));
        Assert.Equal(2, Blobs().Length);
        Assert.Equal(2, archive.NewBlobs.Count);
        Assert.Equal(9, archive.NewBytes);
    }

    [Fact]
    public async Task A_digest_the_site_already_holds_is_not_written_again()
    {
        var known = new HashSet<string>(StringComparer.Ordinal) { Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Text("old"))) };
        var (archive, files) = await ReadAsync(Zip(("index.html", "old"), ("new.html", "new")), New(known));

        Assert.Equal(2, files.Count);
        Assert.Single(archive.NewBlobs);
        Assert.Single(Blobs());
    }

    [Fact]
    public async Task One_top_folder_is_stripped_and_mac_leftovers_are_dropped()
    {
        var (_, files) = await ReadAsync(Zip(("dist/index.html", "x"), ("dist/assets/a.js", "y"), ("__MACOSX/dist/._index.html", "z"), ("dist/.DS_Store", "q")));
        Assert.Equal(["assets/a.js", "index.html"], files.Select(f => f.Path));
    }

    [Fact]
    public async Task The_appledouble_files_of_macos_tar_are_dropped_and_do_not_block_the_strip()
    {
        var (_, files) = await ReadAsync(TarGz(w =>
        {
            w.WriteEntry(File("._out", "apple"));
            w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "out/"));
            w.WriteEntry(File("out/._index.html", "apple"));
            w.WriteEntry(File("out/index.html", "x"));
            w.WriteEntry(File("out/assets/._a.js", "apple"));
            w.WriteEntry(File("out/assets/a.js", "y"));
        }));
        Assert.Equal(["assets/a.js", "index.html"], files.Select(f => f.Path));
    }

    [Fact]
    public async Task A_root_file_keeps_the_folders()
    {
        var (_, files) = await ReadAsync(Zip(("index.html", "x"), ("dist/a.js", "y")));
        Assert.Equal(["dist/a.js", "index.html"], files.Select(f => f.Path));
    }

    [Fact]
    public async Task A_tar_gz_reads_too()
    {
        var (archive, files) = await ReadAsync(TarGz(w =>
        {
            w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "out/"));
            w.WriteEntry(File("out/index.html", "x"));
        }));
        Assert.Equal("tar_gz", archive.Format);
        Assert.Equal(["index.html"], files.Select(f => f.Path));
    }

    [Fact]
    public async Task A_dry_run_hashes_and_counts_but_writes_no_blob()
    {
        var (archive, files) = await ReadAsync(Zip(("index.html", "x")), New(dryRun: true));
        Assert.Single(files);
        Assert.Equal(1, archive.NewBytes);
        Assert.Empty(Blobs());
    }

    [Fact]
    public async Task An_entry_with_more_metadata_than_the_cap_is_refused()
    {
        static byte[] WithComment(int length) => TarGz(w =>
            w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "a.html", new Dictionary<string, string> { ["comment"] = new('a', length) })
            {
                DataStream = new MemoryStream(Text("x")),
            }));
        var room = Limits with { MaxSiteBytes = 4 * 1024 * 1024 };

        await RefusedAsync<SiteArchiveRefusedException>(WithComment(3 * 512 * 1024), New(limits: room));
        Assert.Single((await ReadAsync(WithComment(512 * 1024), New(limits: room))).Files);
    }

    [Fact]
    public async Task A_zip_that_names_fewer_entries_than_it_has_is_refused()
    {
        var zip = Zip([.. Enumerable.Range(0, 15).Select(i => ($"f{i}.html", "x"))]);
        zip[^12] = 1; // The end record's entry counts: on this disk, and in all.
        zip[^14] = 1;

        await RefusedAsync<SiteArchiveRefusedException>(zip);
    }

    public static TheoryData<string, string> RefusedZips => new()
    {
        { "../escape.html", "" },
        { "/abs.html", "" },
        { "a\\b.html", "" },
        { "__orvano/env.js", "" },
        { "dist/__orvano/x.js", "only" },
    };

    [Theory]
    [MemberData(nameof(RefusedZips))]
    public async Task A_bad_path_is_refused(string path, string onlyFolder)
    {
        var entries = onlyFolder == "only" ? new[] { (path, "x") } : new[] { ("index.html", "x"), (path, "x") };
        await RefusedAsync<SiteArchiveRefusedException>(Zip(entries));
    }

    [Fact]
    public async Task A_duplicate_path_and_a_file_that_is_also_a_folder_are_refused()
    {
        await RefusedAsync<SiteArchiveRefusedException>(Zip(("index.html", "x"), ("index.html", "y")));
        await RefusedAsync<SiteArchiveRefusedException>(Zip(("a", "x"), ("a/b.html", "y")));
    }

    [Fact]
    public async Task A_link_is_refused_in_a_zip_and_a_tar()
    {
        await RefusedAsync<SiteArchiveRefusedException>(Zip([("index.html", "x"), ("link", "/etc/passwd")], e =>
        {
            if (e.FullName == "link")
            {
                e.ExternalAttributes = unchecked((int)0xA1FF0000);
            }
        }));
        await RefusedAsync<SiteArchiveRefusedException>(TarGz(w =>
        {
            w.WriteEntry(File("index.html", "x"));
            w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "leak") { LinkName = "../../etc/passwd" });
        }));
        await RefusedAsync<SiteArchiveRefusedException>(TarGz(w =>
        {
            w.WriteEntry(File("index.html", "x"));
            w.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "hard") { LinkName = "index.html" });
        }));
    }

    [Fact]
    public async Task An_encrypted_entry_is_refused()
    {
        await RefusedAsync<SiteArchiveRefusedException>(PatchFlag(Zip(("index.html", "x")), 0x0001));
    }

    [Fact]
    public async Task An_empty_archive_and_one_that_is_not_an_archive_are_refused()
    {
        await RefusedAsync<SiteArchiveRefusedException>(Zip());
        await RefusedAsync<SiteArchiveRefusedException>(Zip(("__MACOSX/._x", "x")));
        await RefusedAsync<SiteArchiveRefusedException>(Text("<html>not an archive</html>"));
        await RefusedAsync<SiteArchiveRefusedException>([]);
    }

    [Fact]
    public async Task Junk_after_the_tar_end_is_refused()
    {
        await RefusedAsync<SiteArchiveRefusedException>(TarGz(w => w.WriteEntry(File("index.html", "x")), trailer: [1, 2, 3]));
    }

    [Fact]
    public async Task A_zip_bomb_stops_at_the_inflated_cap_naming_the_setting()
    {
        var bomb = Zip([("index.html", new string('0', 1024 * 1024))], null, CompressionLevel.SmallestSize);
        Assert.True(bomb.Length < 8 * 1024);
        var error = await RefusedAsync<SiteArchiveTooLargeException>(bomb);
        Assert.Contains("Sites:Uploads:MaxSiteMb", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Too_many_entries_and_too_many_sent_bytes_are_refused_naming_the_setting()
    {
        var many = Zip([.. Enumerable.Range(0, 21).Select(i => ($"f{i}.html", "x"))]);
        Assert.Contains("Sites:Uploads:MaxFiles", (await RefusedAsync<SiteArchiveTooLargeException>(many)).Message, StringComparison.Ordinal);

        var big = Zip([("index.html", Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(1024 * 1024)))], null, CompressionLevel.NoCompression);
        Assert.Contains("Sites:Uploads:MaxUploadMb", (await RefusedAsync<SiteArchiveTooLargeException>(big)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_blob_past_the_project_quota_stops_the_read_and_leaves_no_blob()
    {
        var archive = New(storedBefore: Limits.MaxStoredBytesPerProject - 3);
        await RefusedAsync<SiteStorageFullException>(Zip(("a.html", "ab"), ("b.html", "cd")), archive);
    }
}
