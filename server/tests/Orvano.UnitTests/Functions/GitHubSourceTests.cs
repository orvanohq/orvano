using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Orvano.Contracts;
using Orvano.Modules.Functions.Builds;
using Orvano.Modules.Functions.GitHub;

namespace Orvano.UnitTests.Functions;

/// <summary>
/// Spec 0066: the link field rules (AC-8), which folders a push touches (AC-7) and the GitHub mode of
/// <see cref="SourcePackage"/> (AC-9), including hostile commit archives.
/// </summary>
public sealed class GitHubSourceTests : IDisposable
{
    private static readonly SourceLimits Limits = new(MaxUploadBytes: 4 * 1024 * 1024, MaxSourceBytes: 2 * 1024 * 1024, MaxEntries: 100);

    private static readonly ArchiveLimits Archive = new(MaxInflatedBytes: 4 * 1024 * 1024, MaxArchiveEntries: 200);

    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "orvano-github-source-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_scratch))
        {
            Directory.Delete(_scratch, recursive: true);
        }
    }

    // ---- link rules ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("acme/api")]
    [InlineData("Acme-Inc/my.repo_name")]
    [InlineData("a/b")]
    public void A_repository_owner_and_name_pass(string repository) => Assert.True(LinkRules.IsRepository(repository));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("acme")]
    [InlineData("/api")]
    [InlineData("acme/")]
    [InlineData("acme/api/extra")]
    [InlineData("acme/..")]
    [InlineData("acme/.")]
    [InlineData("-acme/api")]
    [InlineData("acme/a b")]
    public void A_bad_repository_is_refused(string? repository) => Assert.False(LinkRules.IsRepository(repository));

    [Theory]
    [InlineData("main")]
    [InlineData("release/2026.12")]
    [InlineData("feat/github-push")]
    public void A_git_branch_name_passes(string branch) => Assert.True(LinkRules.IsBranch(branch));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("@")]
    [InlineData("HEAD")]
    [InlineData("-main")]
    [InlineData("/main")]
    [InlineData("main/")]
    [InlineData("main.")]
    [InlineData("main.lock")]
    [InlineData("a/b.lock/c")]
    [InlineData("a..b")]
    [InlineData("a@{b")]
    [InlineData("a//b")]
    [InlineData("a b")]
    [InlineData("a~b")]
    [InlineData("a^b")]
    [InlineData("a:b")]
    [InlineData("a?b")]
    [InlineData("a*b")]
    [InlineData("a[b")]
    [InlineData("a\\b")]
    [InlineData("a/.hidden")]
    [InlineData("tab\there")]
    public void A_bad_branch_is_refused(string? branch) => Assert.False(LinkRules.IsBranch(branch));

    [Fact]
    public void A_branch_over_255_bytes_is_refused()
    {
        Assert.True(LinkRules.IsBranch(new string('b', 255)));
        Assert.False(LinkRules.IsBranch(new string('b', 256)));
        Assert.False(LinkRules.IsBranch(new string('é', 128)));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("functions/hello", "functions/hello")]
    [InlineData("api", "api")]
    public void A_folder_is_kept_as_sent(string? folder, string stored) => Assert.Equal(stored, LinkRules.Folder(folder));

    [Theory]
    [InlineData("/functions")]
    [InlineData("functions/")]
    [InlineData("../secrets")]
    [InlineData("functions/../other")]
    [InlineData("functions//hello")]
    [InlineData("./functions")]
    public void A_folder_that_is_not_clean_is_refused(string folder) => Assert.Null(LinkRules.Folder(folder));

    [Fact]
    public void A_folder_over_1024_bytes_is_refused() => Assert.Null(LinkRules.Folder(new string('f', 1025)));

    [Fact]
    public void Each_bad_field_is_named()
    {
        Assert.Null(LinkRules.Check("acme/api", "main", "functions/hello"));
        Assert.Equal("repository", LinkRules.Check("acme", "main", "")!.Field);
        Assert.Equal("branch", LinkRules.Check("acme/api", "a..b", "")!.Field);
        Assert.Equal("folder", LinkRules.Check("acme/api", "main", "../x")!.Field);
    }

    // ---- which folders a push touches ----------------------------------------------------------------------------

    private static GitHubPush Push(params string[]? paths) =>
        new(Guid.NewGuid(), 1, 2, "acme/api", "main", new string('a', 40), DateTimeOffset.UnixEpoch, paths is null ? null : new HashSet<string>(paths, StringComparer.Ordinal));

    [Fact]
    public void A_push_touches_a_folder_only_through_a_path_inside_it()
    {
        var push = Push("functions/hello/index.js", "README.md");
        Assert.True(push.Touches("functions/hello"));
        Assert.True(push.Touches("functions"));
        Assert.True(push.Touches(""));
        Assert.False(push.Touches("functions/hell"));
        Assert.False(push.Touches("functions/other"));
    }

    [Fact]
    public void A_changed_path_equal_to_the_folder_touches_it() => Assert.True(Push("functions/hello").Touches("functions/hello"));

    [Fact]
    public void Unknown_paths_touch_every_folder() => Assert.True(Push(null).Touches("functions/hello"));

    // ---- GitHub archives -----------------------------------------------------------------------------------------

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

        using var gz = new MemoryStream();
        using (var gzip = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(tar.ToArray());
        }

        return gz.ToArray();
    }

    private static PaxTarEntry File(string name, string text) => new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) };

    private static PaxTarEntry Folder(string name) => new(TarEntryType.Directory, name);

    private static void Global(TarWriter writer) => writer.WriteEntry(new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["comment"] = new string('a', 40) }));

    private static byte[] Commit(params (string Path, string Text)[] files) => TarGz(w =>
    {
        Global(w);
        w.WriteEntry(Folder("acme-api-abc1234/"));
        foreach (var (path, text) in files)
        {
            w.WriteEntry(File("acme-api-abc1234/" + path, text));
        }
    });

    private async Task<(PackedSource Packed, Dictionary<string, string> Files)> PackAsync(byte[] archive, string folder, ArchiveLimits? limits = null)
    {
        using var output = new MemoryStream();
        var packed = await SourcePackage.PackGitHubAsync(new MemoryStream(archive), output, _scratch, folder, Limits, limits ?? Archive, TestContext.Current.CancellationToken);
        output.Position = 0;
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new TarReader(output);
        while (await reader.GetNextEntryAsync(cancellationToken: TestContext.Current.CancellationToken) is { } entry)
        {
            if (entry.EntryType == TarEntryType.RegularFile && entry.DataStream is { } data)
            {
                using var text = new StreamReader(data);
                files[entry.Name] = await text.ReadToEndAsync(TestContext.Current.CancellationToken);
            }
        }

        return (packed, files);
    }

    private async Task<Exception> RefusedAsync(byte[] archive, string folder, ArchiveLimits? limits = null)
    {
        var exception = await Record.ExceptionAsync(() => PackAsync(archive, folder, limits));
        Assert.True(exception is SourceRefusedException or SourceTooLargeException, $"Expected a refusal, got {exception?.GetType().Name ?? "none"}.");
        Assert.Empty(Directory.Exists(_scratch) ? Directory.GetFiles(_scratch, "*", SearchOption.AllDirectories) : []);
        return exception!;
    }

    [Fact]
    public async Task Only_the_folder_is_kept_with_its_prefix_stripped()
    {
        var (packed, files) = await PackAsync(Commit(
            ("functions/hello/index.js", "hi"),
            ("functions/hello/lib/util.js", "util"),
            ("functions/hello-world/index.js", "no"),
            ("functions/other/index.js", "no"),
            ("README.md", "# api")), "functions/hello");

        Assert.Equal("github", packed.FormatName);
        Assert.Equal(["index.js", "lib/util.js"], files.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("hi", files["index.js"]);
    }

    [Fact]
    public async Task The_root_folder_keeps_every_file_under_the_top_folder()
    {
        var (_, files) = await PackAsync(Commit(("index.js", "hi"), ("lib/a.js", "a")), "");
        Assert.Equal(["index.js", "lib/a.js"], files.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_missing_folder_is_refused_by_name()
    {
        var exception = await RefusedAsync(Commit(("functions/other/index.js", "x")), "functions/hello");
        Assert.Contains("functions/hello", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Two_top_folders_are_refused() => await RefusedAsync(TarGz(w =>
    {
        w.WriteEntry(File("a/index.js", "a"));
        w.WriteEntry(File("b/index.js", "b"));
    }), "");

    [Fact]
    public async Task A_file_at_the_top_is_refused() => await RefusedAsync(TarGz(w => w.WriteEntry(File("index.js", "a"))), "");

    [Theory]
    [InlineData("acme-api-abc1234/functions/hello/../../../escape.js")]
    [InlineData("acme-api-abc1234/functions/hello//index.js")]
    public async Task An_escaping_path_in_the_folder_is_refused(string name) => await RefusedAsync(TarGz(w =>
    {
        w.WriteEntry(Folder("acme-api-abc1234/"));
        w.WriteEntry(File(name, "x"));
    }), "functions/hello");

    [Theory]
    [InlineData(TarEntryType.HardLink)]
    [InlineData(TarEntryType.CharacterDevice)]
    [InlineData(TarEntryType.BlockDevice)]
    [InlineData(TarEntryType.Fifo)]
    public async Task A_special_entry_in_the_folder_is_refused(TarEntryType type) => await RefusedAsync(TarGz(w =>
    {
        w.WriteEntry(Folder("acme-api-abc1234/"));
        w.WriteEntry(File("acme-api-abc1234/fn/index.js", "x"));
        var special = new PaxTarEntry(type, "acme-api-abc1234/fn/special");
        if (type == TarEntryType.HardLink)
        {
            special.LinkName = "acme-api-abc1234/fn/index.js";
        }

        w.WriteEntry(special);
    }), "fn");

    [Fact]
    public async Task A_symlink_out_of_the_folder_is_refused() => await RefusedAsync(TarGz(w =>
    {
        w.WriteEntry(Folder("acme-api-abc1234/"));
        w.WriteEntry(File("acme-api-abc1234/fn/index.js", "x"));
        w.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "acme-api-abc1234/fn/leak") { LinkName = "../../../etc/passwd" });
    }), "fn");

    [Fact]
    public async Task Too_many_entries_in_the_archive_are_refused_even_outside_the_folder()
    {
        var files = Enumerable.Range(0, 50).Select(i => ($"other/{i}.js", "x")).Append(("fn/index.js", "x")).ToArray();
        var exception = await RefusedAsync(Commit(files), "fn", Archive with { MaxArchiveEntries = 20 });
        Assert.IsType<SourceTooLargeException>(exception);
    }

    [Fact]
    public async Task An_archive_that_inflates_past_the_cap_is_refused()
    {
        var big = new string('z', 512 * 1024);
        var exception = await RefusedAsync(Commit(("other/big.txt", big), ("fn/index.js", "x")), "fn", Archive with { MaxInflatedBytes = 256 * 1024 });
        Assert.IsType<SourceTooLargeException>(exception);
    }

    [Fact]
    public async Task A_kept_tree_over_the_source_cap_is_refused()
    {
        var big = new string('z', 3 * 1024 * 1024);
        var exception = await RefusedAsync(Commit(("fn/big.txt", big)), "fn", Archive with { MaxInflatedBytes = 8 * 1024 * 1024 });
        Assert.IsType<SourceTooLargeException>(exception);
    }

    [Fact]
    public async Task Bytes_after_the_end_of_the_tar_are_refused() =>
        await RefusedAsync(TarGz(w =>
        {
            w.WriteEntry(Folder("acme-api-abc1234/"));
            w.WriteEntry(File("acme-api-abc1234/fn/index.js", "x"));
        }, trailer: Encoding.UTF8.GetBytes(new string('j', 2048))), "fn");

    [Fact]
    public async Task Bytes_that_are_not_gzip_are_refused() => await RefusedAsync(Encoding.UTF8.GetBytes("<html>not an archive</html>"), "fn");
}
