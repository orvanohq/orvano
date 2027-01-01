using System.Formats.Tar;
using Orvano.Executor.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>The build source rewrite (spec 0053, AC-5): only the kept fields reach Docker, under workspace/.</summary>
public sealed class SourceArchiveTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_source_is_written_again_under_workspace_owned_by_10001_with_safe_modes()
    {
        var tar = Tar(
            File("src/app.js", "console.log(1)", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.SetUser | UnixFileMode.OtherWrite),
            Link("current", "src"),
            new PaxTarEntry(TarEntryType.Directory, "assets/") { Mode = (UnixFileMode)0b111_111_111 | UnixFileMode.StickyBit, Uid = 0, UserName = "root" });

        var entries = await RewriteAsync(tar);

        Assert.Equal("workspace/", entries[0].Name.TrimEnd('/') + "/");
        Assert.All(entries, e =>
        {
            Assert.StartsWith("workspace", e.Name, StringComparison.Ordinal);
            Assert.Equal(10001, e.Uid);
            Assert.Equal(10001, e.Gid);
            Assert.Equal("", ((PosixTarEntry)e).UserName);
            Assert.Equal(0, (int)e.Mode & ~0b111_101_101);
        });
        var file = entries.Single(e => e.Name == "workspace/src/app.js");
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, file.Mode);
        Assert.Contains(entries, e => e.Name.TrimEnd('/') == "workspace/src" && e.EntryType == TarEntryType.Directory);
        Assert.Equal("src", entries.Single(e => e.Name == "workspace/current").LinkName);
        Assert.Equal(TarEntryType.Directory, entries.Single(e => e.Name.TrimEnd('/') == "workspace/assets").EntryType);
    }

    [Fact]
    public async Task Pax_records_and_extended_attributes_are_dropped()
    {
        var entry = new PaxTarEntry(TarEntryType.RegularFile, "a.txt", new Dictionary<string, string>
        {
            ["SCHILY.xattr.security.capability"] = "x",
            ["SCHILY.xattr.user.note"] = "y",
        })
        { DataStream = new MemoryStream("a"u8.ToArray()) };

        var entries = await RewriteAsync(Tar(entry));

        var written = Assert.IsType<PaxTarEntry>(entries.Single(e => e.Name == "workspace/a.txt"));
        Assert.DoesNotContain(written.ExtendedAttributes.Keys, k => k.StartsWith("SCHILY", StringComparison.Ordinal));
    }

    public static TheoryData<string, TarEntry[]> BadArchives => new()
    {
        { "absolute path", [File("/etc/passwd", "x")] },
        { "dot dot", [File("../escape", "x")] },
        { "dot dot inside", [File("a/../../escape", "x")] },
        { "long path", [File(new string('a', 1025), "x")] },
        { "duplicate", [File("a.txt", "x"), File("a.txt", "y")] },
        { "hard link", [File("a.txt", "x"), new PaxTarEntry(TarEntryType.HardLink, "b.txt") { LinkName = "a.txt" }] },
        { "absolute symlink", [Link("passwd", "/etc/passwd")] },
        { "escaping symlink", [Link("up", "../..")] },
        { "escaping nested symlink", [Link("a/b/up", "../../../x")] },
        { "file under a symlink", [Link("dir", "real"), File("dir/x", "x")] },
        { "link through a link", [Link("a", "sub"), Link("b", "a/x")] },
        { "character device", [new PaxTarEntry(TarEntryType.CharacterDevice, "null") { DeviceMajor = 1, DeviceMinor = 3 }] },
        { "block device", [new PaxTarEntry(TarEntryType.BlockDevice, "sda") { DeviceMajor = 8, DeviceMinor = 0 }] },
        { "fifo", [new PaxTarEntry(TarEntryType.Fifo, "pipe")] },
        { "backslash", [File("a\\b", "x")] },
        { "control character", [File("a\u0007b", "x")] },
        { "delete character", [File("a\u007fb", "x")] },
        { "file then a path under it", [File("a", "x"), File("a/b", "y")] },
        { "path under it then the file", [File("a/b", "y"), File("a", "x")] },
        { "folder then a file of its name", [new PaxTarEntry(TarEntryType.Directory, "a/"), File("a", "x")] },
        { "file then a folder of its name", [File("a", "x"), new PaxTarEntry(TarEntryType.Directory, "a/")] },
        { "folder twice", [new PaxTarEntry(TarEntryType.Directory, "a/"), new PaxTarEntry(TarEntryType.Directory, "a/")] },
        { "link with a control character", [Link("l", "a\nb")] },
    };

    [Theory]
    [MemberData(nameof(BadArchives))]
    public async Task An_archive_that_breaks_a_rule_is_refused(string why, TarEntry[] entries)
    {
        Assert.NotNull(why);
        await Assert.ThrowsAsync<SourceInvalidException>(() => RewriteAsync(Tar(entries)));
    }

    /// <summary>A PAX record, a global one, a GNU long name and a GNU long link, each declaring more than it may hold, or than memory can.</summary>
    [Theory]
    [InlineData('x', 500L * 1024 * 1024)]
    [InlineData('g', 500L * 1024 * 1024)]
    [InlineData('L', 500L * 1024 * 1024)]
    [InlineData('K', 500L * 1024 * 1024)]
    [InlineData('x', 4L * 1024 * 1024 * 1024)]
    [InlineData('g', 4L * 1024 * 1024 * 1024)]
    [InlineData('L', 4L * 1024 * 1024 * 1024)]
    [InlineData('K', 4L * 1024 * 1024 * 1024)]
    public async Task Metadata_over_the_cap_is_refused_before_it_is_read(char type, long size)
    {
        var header = new byte[1024];
        System.Text.Encoding.ASCII.GetBytes("name").CopyTo(header, 0);
        System.Text.Encoding.ASCII.GetBytes("0000644\00000000\00000000\0").CopyTo(header, 100);
        System.Text.Encoding.ASCII.GetBytes(Convert.ToString(size, 8).PadLeft(11, '0') + "\000000000000\0        ").CopyTo(header, 124);
        header[156] = (byte)type;
        System.Text.Encoding.ASCII.GetBytes(type is 'x' or 'g' ? "ustar\000" : "ustar  \0").CopyTo(header, 257);
        System.Text.Encoding.ASCII.GetBytes(Convert.ToString(header.Sum(b => b), 8).PadLeft(6, '0') + "\0 ").CopyTo(header, 148);

        // Every stream here is in memory, so the whole read runs on this thread.
        var before = GC.GetAllocatedBytesForCurrentThread();
        await Assert.ThrowsAsync<SourceInvalidException>(() => RewriteAsync(new MemoryStream(header)));
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 8 * 1024 * 1024);
    }

    [Theory]
    [InlineData('S')]
    [InlineData('M')]
    [InlineData('V')]
    [InlineData('D')]
    [InlineData('N')]
    [InlineData('Z')]
    public async Task An_entry_type_the_reader_does_not_know_is_an_invalid_source(char type)
    {
        var header = new byte[1024];
        System.Text.Encoding.ASCII.GetBytes("name").CopyTo(header, 0);
        System.Text.Encoding.ASCII.GetBytes("0000644\00000000\00000000\000000000000\000000000000\0        ").CopyTo(header, 100);
        header[156] = (byte)type;
        System.Text.Encoding.ASCII.GetBytes("ustar  \0").CopyTo(header, 257);
        System.Text.Encoding.ASCII.GetBytes(Convert.ToString(header.Sum(b => b), 8).PadLeft(6, '0') + "\0 ").CopyTo(header, 148);

        await Assert.ThrowsAsync<SourceInvalidException>(() => RewriteAsync(new MemoryStream(header)));
    }

    [Fact]
    public async Task Long_names_and_links_within_the_cap_are_read_and_an_entry_with_a_larger_record_is_refused()
    {
        var name = string.Join('/', Enumerable.Repeat(new string('n', 90), 8));
        foreach (var format in new[] { TarEntryFormat.Gnu, TarEntryFormat.Pax })
        {
            var stream = new MemoryStream();
            using (var writer = new TarWriter(stream, format, leaveOpen: true))
            {
                TarEntry file = format is TarEntryFormat.Gnu ? new GnuTarEntry(TarEntryType.RegularFile, name) : new PaxTarEntry(TarEntryType.RegularFile, name);
                file.DataStream = new MemoryStream(new byte[700]);
                writer.WriteEntry(file);
                TarEntry link = format is TarEntryFormat.Gnu ? new GnuTarEntry(TarEntryType.SymbolicLink, name + "l") : new PaxTarEntry(TarEntryType.SymbolicLink, name + "l");
                link.LinkName = new string('n', 90) + "m";
                writer.WriteEntry(link);
            }

            stream.Position = 0;
            var entries = await RewriteAsync(stream);
            Assert.Equal(700, entries.Single(e => e.Name == "workspace/" + name).Length);
            Assert.Contains(entries, e => e.Name == "workspace/" + name + "l");
        }

        var bloated = new PaxTarEntry(TarEntryType.RegularFile, "a.txt", new Dictionary<string, string> { ["comment"] = new('a', 3 * 512 * 1024) });
        await Assert.ThrowsAsync<SourceInvalidException>(() => RewriteAsync(Tar(bloated)));
    }

    [Fact]
    public async Task A_folder_entry_after_its_files_keeps_the_implied_folder()
    {
        var entries = await RewriteAsync(Tar(File("a/b.txt", "x"), new PaxTarEntry(TarEntryType.Directory, "a/")));

        Assert.Single(entries, e => e.Name.TrimEnd('/') == "workspace/a");
    }

    [Fact]
    public async Task A_body_that_is_not_a_tar_is_refused() =>
        await Assert.ThrowsAsync<SourceInvalidException>(() => RewriteAsync(new MemoryStream(new byte[2048].Select((_, i) => (byte)(i % 251 + 1)).ToArray())));

    [Fact]
    public async Task More_entries_than_the_cap_are_refused() =>
        await Assert.ThrowsAsync<SourceInvalidException>(() => RewriteAsync(Tar([.. Enumerable.Range(0, 6).Select(i => File($"f{i}", "x"))]), maxEntries: 5));

    [Fact]
    public async Task A_tar_over_the_size_cap_is_too_large() =>
        await Assert.ThrowsAsync<SourceTooLargeException>(() => RewriteAsync(Tar(File("big", new string('x', 64 * 1024))), maxBytes: 16 * 1024));

    [Theory]
    [InlineData("a/b/c", "a/b/c")]
    [InlineData("./a/b/", "a/b")]
    [InlineData("a//b", null)]
    [InlineData("a/./b", null)]
    [InlineData("/a", null)]
    [InlineData("a/..", null)]
    public void Clean_keeps_plain_relative_paths(string name, string? expected) => Assert.Equal(expected, SourceArchive.Clean(name));

    private static async Task<List<TarEntry>> RewriteAsync(Stream source, long maxBytes = 10 * 1024 * 1024, int maxEntries = 1000)
    {
        using var output = new MemoryStream();
        await SourceArchive.RewriteAsync(source, output, maxBytes, maxEntries, Cancel);
        output.Position = 0;
        var entries = new List<TarEntry>();
        using var reader = new TarReader(output);
        while (reader.GetNextEntry(copyData: true) is { } entry)
        {
            entries.Add(entry);
        }

        return entries;
    }

    private static PaxTarEntry File(string name, string content, UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite) =>
        new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)), Mode = mode };

    private static PaxTarEntry Link(string name, string target) => new(TarEntryType.SymbolicLink, name) { LinkName = target };

    private static MemoryStream Tar(params TarEntry[] entries)
    {
        var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                writer.WriteEntry(entry);
            }
        }

        stream.Position = 0;
        return stream;
    }
}
