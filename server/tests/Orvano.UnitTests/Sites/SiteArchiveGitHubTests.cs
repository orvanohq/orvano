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
/// The GitHub mode of <see cref="SiteArchive"/> (spec 0087, AC-7): a commit's archive with one top folder, read only
/// below the linked folder, under the inflated and entry caps, with every upload rule on what it keeps.
/// </summary>
public sealed class SiteArchiveGitHubTests : IDisposable
{
    private const string Top = "octo-shop-abc1234/";
    private static readonly ArchiveLimits Limits = new(MaxUploadBytes: long.MaxValue, MaxSiteBytes: 256 * 1024, MaxFiles: 20, MaxStoredBytesPerProject: 1024 * 1024);
    private static readonly ProjectId Project = ProjectId.New();
    private static readonly SiteId Site = SiteId.New();

    private readonly string _root = Path.Combine(Path.GetTempPath(), "orvano-site-archive-github-tests", Guid.NewGuid().ToString("N"));
    private readonly SiteFiles _files;

    public SiteArchiveGitHubTests() => _files = new SiteFiles(Options.Create(new SitesOptions { RootPath = _root }));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static PaxTarEntry File(string name, string text) => new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) };

    private static PaxTarEntry Folder(string name) => new(TarEntryType.Directory, name);

    /// <summary>A GitHub style archive: the global header naming the commit, then the given entries.</summary>
    private static byte[] Commit(IEnumerable<TarEntry> entries, byte[]? trailer = null)
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["comment"] = new string('a', 40) }));
            foreach (var entry in entries)
            {
                writer.WriteEntry(entry);
            }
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

    private SiteArchive New() => new(_files, Project, Site, new HashSet<string>(StringComparer.Ordinal), 0, Limits, dryRun: false);

    private Task<IReadOnlyList<ArchiveFile>> ReadAsync(byte[] archive, string folder, long maxInflated = 10 * 1024 * 1024, int maxEntries = 1000) =>
        New().ReadGitHubAsync(new MemoryStream(archive), folder, maxInflated, maxEntries, Cancel);

    private async Task<T> RefusedAsync<T>(byte[] archive, string folder, long maxInflated = 10 * 1024 * 1024, int maxEntries = 1000)
        where T : Exception
    {
        var reader = New();
        var error = await Assert.ThrowsAsync<T>(() => reader.ReadGitHubAsync(new MemoryStream(archive), folder, maxInflated, maxEntries, Cancel));
        reader.DeleteFresh();
        Assert.Empty(Directory.Exists(_files.Temp) ? Directory.GetFiles(_files.Temp, "*", SearchOption.AllDirectories) : []);
        return error;
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(1, false)]
    public async Task A_source_s_tar_counts_against_the_source_cap_entry_headers_included(int files, bool refused)
    {
        var limits = Limits with { MaxSiteBytes = 4096, SiteBytesSetting = "Sites:Builds:MaxSourceMb" };
        await using var tar = new SourceTar(_files);
        var reader = new SiteArchive(_files, Project, Site, new HashSet<string>(StringComparer.Ordinal), 0, limits, dryRun: false, tar);
        var commit = Commit([Folder(Top), File(Top + "package.json", "{}"), .. Enumerable.Range(0, files).Select(i => File($"{Top}f{i}.js", "1"))]);
        await reader.ReadGitHubAsync(new MemoryStream(commit), "", 10 * 1024 * 1024, 1000, Cancel);

        if (refused)
        {
            var error = await Assert.ThrowsAsync<SiteArchiveTooLargeException>(() => tar.FinishAsync(reader.Strip, Cancel));
            Assert.Contains("Sites:Builds:MaxSourceMb", error.Message, StringComparison.Ordinal);
            return;
        }

        await tar.FinishAsync(reader.Strip, Cancel);
        Assert.InRange(tar.Size, 1, 4096);
    }

    [Fact]
    public async Task The_linked_folder_becomes_the_root_and_the_rest_is_skipped()
    {
        var files = await ReadAsync(Commit([Folder(Top), Folder(Top + "site/"), File(Top + "site/index.html", "<p>hi</p>"), Folder(Top + "site/css/"),
            File(Top + "site/css/a.css", "a{}"), File(Top + "README.md", "readme"), File(Top + "sites/other.html", "not this")]), "site");

        Assert.Equal(["css/a.css", "index.html"], files.Select(f => f.Path));
    }

    [Fact]
    public async Task An_empty_folder_keeps_the_whole_commit_with_only_the_top_folder_removed()
    {
        var files = await ReadAsync(Commit([Folder(Top), File(Top + "index.html", "x"), File(Top + "docs/a.html", "y")]), "");

        Assert.Equal(["docs/a.html", "index.html"], files.Select(f => f.Path));
    }

    [Fact]
    public async Task An_entry_with_more_metadata_than_the_cap_is_refused_even_outside_the_folder()
    {
        var bloated = new PaxTarEntry(TarEntryType.RegularFile, Top + "other.txt", new Dictionary<string, string> { ["comment"] = new('a', 3 * 512 * 1024) });
        await RefusedAsync<SiteArchiveRefusedException>(Commit([Folder(Top), File(Top + "site/index.html", "x"), bloated]), "site");
    }

    [Fact]
    public async Task A_link_outside_the_folder_is_skipped_but_one_inside_is_refused()
    {
        var outside = new PaxTarEntry(TarEntryType.SymbolicLink, Top + "scripts/run") { LinkName = "/etc/passwd" };
        var files = await ReadAsync(Commit([Folder(Top), outside, File(Top + "site/index.html", "x")]), "site");
        Assert.Equal(["index.html"], files.Select(f => f.Path));

        var symbolic = new PaxTarEntry(TarEntryType.SymbolicLink, Top + "site/evil") { LinkName = "../../secret" };
        var error = await RefusedAsync<SiteArchiveRefusedException>(Commit([Folder(Top), File(Top + "site/index.html", "x"), symbolic]), "site");
        Assert.Contains("symbolic link", error.Message, StringComparison.Ordinal);

        var hard = new PaxTarEntry(TarEntryType.HardLink, Top + "site/copy") { LinkName = Top + "site/index.html" };
        error = await RefusedAsync<SiteArchiveRefusedException>(Commit([Folder(Top), File(Top + "site/index.html", "x"), hard]), "site");
        Assert.Contains("hard link", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_top_folder_or_an_absolute_path_is_refused()
    {
        var error = await RefusedAsync<SiteArchiveRefusedException>(Commit([Folder(Top), File(Top + "index.html", "x"), File("other-top/index.html", "y")]), "");
        Assert.Contains("more than one top folder", error.Message, StringComparison.Ordinal);

        error = await RefusedAsync<SiteArchiveRefusedException>(Commit([File("/index.html", "x")]), "");
        Assert.Contains("absolute path", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_entry_counts_against_the_entry_cap_even_outside_the_folder()
    {
        var entries = new List<TarEntry> { Folder(Top), File(Top + "site/index.html", "x") };
        entries.AddRange(Enumerable.Range(0, 10).Select(i => File(Top + $"other/{i}.txt", "o")));

        // 1 global header + 12 entries: a cap of 12 refuses, though only one file is kept.
        var error = await RefusedAsync<SiteArchiveTooLargeException>(Commit(entries), "site", maxEntries: 12);
        Assert.Contains("MaxArchiveEntries", error.Message, StringComparison.Ordinal);
        Assert.Single(await ReadAsync(Commit(entries), "site", maxEntries: 13));
    }

    [Fact]
    public async Task The_inflated_cap_counts_the_whole_archive()
    {
        var big = new string('z', 200 * 1024);
        var archive = Commit([Folder(Top), File(Top + "site/index.html", "x"), File(Top + "assets/big.bin", big)]);

        var error = await RefusedAsync<SiteArchiveTooLargeException>(archive, "site", maxInflated: 100 * 1024);
        Assert.Contains("MaxArchiveInflatedMb", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Data_after_the_tar_is_refused_but_zero_padding_is_not()
    {
        var entries = new TarEntry[] { Folder(Top), File(Top + "index.html", "x") };
        Assert.Single(await ReadAsync(Commit(entries, trailer: new byte[4096]), ""));

        var error = await RefusedAsync<SiteArchiveRefusedException>(Commit(entries, trailer: [.. new byte[1024], .. "smuggled"u8.ToArray(), .. new byte[512]]), "");
        Assert.Contains("after the end of the tar", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_folder_with_no_file_is_refused()
    {
        var error = await RefusedAsync<SiteArchiveRefusedException>(Commit([Folder(Top), File(Top + "README.md", "x")]), "site");
        Assert.Contains("no file in site", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_kept_path_still_passes_the_upload_rules()
    {
        // The reserved folder is refused inside the linked folder like in an upload.
        await RefusedAsync<SiteArchiveRefusedException>(Commit([Folder(Top), File(Top + "site/index.html", "x"), File(Top + "site/__orvano/x.json", "{}")]), "site");
    }

    [Fact]
    public async Task Not_a_gzip_is_refused()
    {
        var reader = New();
        var error = await Assert.ThrowsAnyAsync<Exception>(() => reader.ReadGitHubAsync(new MemoryStream(Encoding.UTF8.GetBytes("not an archive at all")), "",
            1024 * 1024, 100, Cancel));
        Assert.True(error is SiteArchiveRefusedException or InvalidDataException, error.GetType().Name);
    }
}
