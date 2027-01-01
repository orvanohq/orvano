using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Orvano.Modules.Functions.Builds;

namespace Orvano.UnitTests.Functions;

/// <summary>
/// Hostile and odd archives through <see cref="SourcePackage"/> (spec 0055, AC-6): every refusal is a
/// <see cref="SourceRefusedException"/> or <see cref="SourceTooLargeException"/>, and no scratch file outlives the call.
/// </summary>
public sealed class SourcePackageTests : IDisposable
{
    private static readonly SourceLimits Limits = new(MaxUploadBytes: 4 * 1024 * 1024, MaxSourceBytes: 2 * 1024 * 1024, MaxEntries: 100);

    private readonly string _scratch = Path.Combine(Path.GetTempPath(), "orvano-source-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_scratch))
        {
            Directory.Delete(_scratch, recursive: true);
        }
    }

    // ---- building archives ------------------------------------------------------------------------------------

    private static byte[] Zip(params (string Name, byte[] Data)[] entries) => Zip(entries, null);

    private static byte[] Zip((string Name, byte[] Data)[] entries, Action<ZipArchiveEntry>? each, CompressionLevel level = CompressionLevel.Optimal)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in entries)
            {
                var entry = zip.CreateEntry(name, level);
                each?.Invoke(entry);
                using var stream = entry.Open();
                stream.Write(data);
            }
        }

        return memory.ToArray();
    }

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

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

    private static PaxTarEntry File(string name, string text, UnixFileMode? mode = null)
    {
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Text(text)) };
        if (mode is { } m)
        {
            entry.Mode = m;
        }

        return entry;
    }

    private static PaxTarEntry Link(TarEntryType type, string name, string target) => new(type, name) { LinkName = target };

    private async Task<(PackedSource Packed, List<TarEntry> Entries, Dictionary<string, string> Files)> PackAsync(byte[] upload, SourceLimits? limits = null)
    {
        using var output = new MemoryStream();
        var packed = await SourcePackage.PackAsync(new MemoryStream(upload), output, _scratch, limits ?? Limits, TestContext.Current.CancellationToken);
        output.Position = 0;
        var entries = new List<TarEntry>();
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new TarReader(output);
        while (reader.GetNextEntry(copyData: true) is { } entry)
        {
            entries.Add(entry);
            if (entry.DataStream is { } data)
            {
                files[entry.Name] = new StreamReader(data).ReadToEnd();
            }
        }

        Assert.Empty(ScratchFiles());
        return (packed, entries, files);
    }

    private async Task<T> RefusedAsync<T>(byte[] upload, SourceLimits? limits = null)
        where T : Exception
    {
        using var output = new MemoryStream();
        var error = await Assert.ThrowsAsync<T>(() => SourcePackage.PackAsync(new MemoryStream(upload), output, _scratch, limits ?? Limits, TestContext.Current.CancellationToken));
        Assert.Empty(ScratchFiles());
        return error;
    }

    private string[] ScratchFiles() => Directory.Exists(_scratch) ? Directory.GetFiles(_scratch, "*", SearchOption.AllDirectories) : [];

    // Patches the general purpose flag and the method of every local and central header of a zip.
    private static byte[] PatchZip(byte[] zip, ushort? flag = null, ushort? method = null, uint? size = null)
    {
        var bytes = zip.ToArray();
        for (var i = 0; i + 4 <= bytes.Length; i++)
        {
            var signature = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(i));
            var (flagAt, methodAt, sizeAt) = signature switch
            {
                0x04034b50 => (6, 8, 22),
                0x02014b50 => (8, 10, 24),
                _ => (-1, -1, -1),
            };
            if (flagAt < 0)
            {
                continue;
            }

            if (flag is { } f)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i + flagAt), (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i + flagAt)) | f));
            }

            if (method is { } m)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i + methodAt), m);
            }

            if (size is { } s)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i + sizeAt), s);
            }
        }

        return bytes;
    }

    // ---- what passes ------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_zip_and_a_tar_gz_of_the_same_folder_give_the_same_files_and_a_single_top_folder_is_stripped()
    {
        var zip = await PackAsync(Zip(("hello/package.json", Text("{}")), ("hello/index.js", Text("ok")), ("__MACOSX/hello/._index.js", Text("junk")),
            ("hello/.DS_Store", Text("junk"))));
        var tar = await PackAsync(TarGz(w =>
        {
            w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "hello/"));
            w.WriteEntry(File("hello/package.json", "{}"));
            w.WriteEntry(File("hello/index.js", "ok"));
        }));

        Assert.Equal(SourceFormat.Zip, zip.Packed.Format);
        Assert.Equal(SourceFormat.TarGz, tar.Packed.Format);
        foreach (var result in new[] { zip, tar })
        {
            Assert.Equal(["index.js", "package.json"], result.Files.Keys.Order(StringComparer.Ordinal));
            Assert.Equal("ok", result.Files["index.js"]);
            Assert.All(result.Entries, e => Assert.Equal(0, e.Uid));
            Assert.Matches("^[0-9a-f]{64}$", result.Packed.Sha256);
        }
    }

    [Fact]
    public async Task Modes_lose_setuid_setgid_sticky_and_group_or_other_write()
    {
        var all = (UnixFileMode)0xFFF;
        var result = await PackAsync(TarGz(w =>
        {
            w.WriteEntry(File("run.sh", "#!/bin/sh", all));
            w.WriteEntry(File("plain.txt", "x", UnixFileMode.UserRead));
        }));

        var run = result.Entries.Single(e => e.Name == "run.sh");
        Assert.Equal((UnixFileMode)0x1ED, run.Mode);
        Assert.Equal(UnixFileMode.UserRead, result.Entries.Single(e => e.Name == "plain.txt").Mode);
    }

    [Fact]
    public async Task A_relative_link_inside_the_folder_is_kept()
    {
        var result = await PackAsync(TarGz(w =>
        {
            w.WriteEntry(File("lib/real.js", "x"));
            w.WriteEntry(Link(TarEntryType.SymbolicLink, "alias.js", "lib/real.js"));
        }));

        Assert.Equal("lib/real.js", result.Entries.Single(e => e.Name == "alias.js").LinkName);
    }

    [Fact]
    public async Task An_empty_zip_is_a_valid_empty_source()
    {
        var result = await PackAsync(Zip());

        Assert.Empty(result.Files);
    }

    // ---- paths ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("../evil.js")]
    [InlineData("a/../../evil.js")]
    [InlineData("/etc/passwd")]
    [InlineData("a\\b.js")]
    [InlineData("a/./b.js")]
    [InlineData("a//b.js")]
    [InlineData("bad\u0001name.js")]
    [InlineData("bad\u007fname.js")]
    public async Task A_zip_entry_with_a_bad_path_is_refused(string name)
    {
        await RefusedAsync<SourceRefusedException>(Zip((name, Text("x"))));
    }

    [Theory]
    [InlineData("../evil.js")]
    [InlineData("/abs.js")]
    [InlineData("a\\b.js")]
    [InlineData("nul\0name")]
    public async Task A_tar_entry_with_a_bad_path_is_refused(string name)
    {
        await RefusedAsync<SourceRefusedException>(TarGz(w => w.WriteEntry(File(name, "x"))));
    }

    [Fact]
    public async Task A_path_over_1024_bytes_is_refused()
    {
        await RefusedAsync<SourceRefusedException>(TarGz(w => w.WriteEntry(File(string.Join('/', Enumerable.Repeat(new string('a', 100), 11)), "x"))));
    }

    [Fact]
    public async Task The_same_path_twice_and_a_file_that_is_also_a_folder_are_refused()
    {
        await RefusedAsync<SourceRefusedException>(Zip(("a.js", Text("1")), ("a.js", Text("2"))));
        await RefusedAsync<SourceRefusedException>(Zip(("a", Text("1")), ("a/b.js", Text("2"))));
        await RefusedAsync<SourceRefusedException>(TarGz(w =>
        {
            w.WriteEntry(File("a/b.js", "1"));
            w.WriteEntry(File("a", "2"));
        }));
    }

    [Fact]
    public async Task More_entries_than_the_cap_are_refused()
    {
        var entries = Enumerable.Range(0, 101).Select(i => ($"f{i}.txt", Text("x"))).ToArray();

        await RefusedAsync<SourceRefusedException>(Zip(entries));
    }

    // ---- links and special entries ------------------------------------------------------------------------------

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("/etc/passwd")]
    [InlineData("lib/../../outside")]
    public async Task A_link_that_leaves_the_folder_is_refused(string target)
    {
        await RefusedAsync<SourceRefusedException>(TarGz(w => w.WriteEntry(Link(TarEntryType.SymbolicLink, "escape", target))));
    }

    [Fact]
    public async Task An_entry_under_an_earlier_link_is_refused()
    {
        await RefusedAsync<SourceRefusedException>(TarGz(w =>
        {
            w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "lib/"));
            w.WriteEntry(Link(TarEntryType.SymbolicLink, "alias", "lib"));
            w.WriteEntry(File("alias/planted.js", "x"));
        }));
    }

    [Fact]
    public async Task A_link_left_pointing_outside_by_the_top_folder_strip_is_refused()
    {
        // Inside the archive "app/up" points at "app/..", the archive root; once "app/" is stripped it would leave.
        await RefusedAsync<SourceRefusedException>(TarGz(w =>
        {
            w.WriteEntry(new PaxTarEntry(TarEntryType.Directory, "app/"));
            w.WriteEntry(File("app/index.js", "x"));
            w.WriteEntry(Link(TarEntryType.SymbolicLink, "app/up", "../app2"));
        }));
    }

    [Fact]
    public async Task Hard_links_devices_and_fifos_are_refused()
    {
        await RefusedAsync<SourceRefusedException>(TarGz(w =>
        {
            w.WriteEntry(File("a.js", "x"));
            w.WriteEntry(Link(TarEntryType.HardLink, "b.js", "a.js"));
        }));
        await RefusedAsync<SourceRefusedException>(TarGz(w => w.WriteEntry(new PaxTarEntry(TarEntryType.CharacterDevice, "null"))));
        await RefusedAsync<SourceRefusedException>(TarGz(w => w.WriteEntry(new PaxTarEntry(TarEntryType.BlockDevice, "disk"))));
        await RefusedAsync<SourceRefusedException>(TarGz(w => w.WriteEntry(new PaxTarEntry(TarEntryType.Fifo, "pipe"))));
    }

    [Fact]
    public async Task An_entry_with_more_metadata_than_the_cap_is_refused()
    {
        static byte[] WithComment(int length) => TarGz(w =>
            w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "a.js", new Dictionary<string, string> { ["comment"] = new('a', length) })
            {
                DataStream = new MemoryStream(Text("x")),
            }));

        Assert.Equal(["a.js"], (await PackAsync(WithComment(512 * 1024))).Files.Keys);
        await RefusedAsync<SourceRefusedException>(WithComment(3 * 512 * 1024));
    }

    [Fact]
    public async Task A_sparse_entry_is_refused()
    {
        // TarWriter will not write a sparse entry, so a regular GNU entry gets the type 'S' and a fixed checksum.
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Gnu, leaveOpen: true))
        {
            writer.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, "sparse.bin") { DataStream = new MemoryStream(new byte[512]) });
        }

        var bytes = tar.ToArray();
        bytes[156] = (byte)'S';
        Array.Fill(bytes, (byte)' ', 148, 8);
        var sum = bytes.AsSpan(0, 512).ToArray().Sum(b => b);
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(bytes, 148);

        using var gz = new MemoryStream();
        using (var gzip = new GZipStream(gz, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(bytes);
        }

        await RefusedAsync<SourceRefusedException>(gz.ToArray());
    }

    [Fact]
    public async Task A_zip_entry_marked_as_a_link_is_refused()
    {
        var zip = Zip([("link", Text("/etc/passwd"))], e => e.ExternalAttributes = unchecked((int)0xA1FF0000));

        await RefusedAsync<SourceRefusedException>(zip);
    }

    // ---- zip features ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_encrypted_zip_entry_is_refused()
    {
        await RefusedAsync<SourceRefusedException>(PatchZip(Zip(("a.js", Text("x"))), flag: 1));
    }

    [Theory]
    [InlineData((ushort)9)]
    [InlineData((ushort)12)]
    [InlineData((ushort)14)]
    public async Task A_zip_entry_with_another_method_is_refused(ushort method)
    {
        await RefusedAsync<SourceRefusedException>(PatchZip(Zip(("a.js", Text("x"))), method: method));
    }

    // ---- bombs and caps ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_zip_bomb_is_stopped_by_the_inflated_bytes()
    {
        var zeros = new byte[8 * 1024 * 1024];
        var bomb = Zip(("zeros.bin", zeros));
        Assert.True(bomb.Length < Limits.MaxUploadBytes);

        var error = await RefusedAsync<SourceTooLargeException>(bomb);

        Assert.True(error.IsUnpacked);
    }

    [Fact]
    public async Task A_zip_that_names_fewer_entries_than_it_has_is_refused()
    {
        var zip = Zip([.. Enumerable.Range(0, 50).Select(i => ($"f{i}.js", Text("x")))]);
        zip[^12] = 1; // The end record's entry counts: on this disk, and in all.
        zip[^14] = 1;

        await RefusedAsync<SourceRefusedException>(zip);
    }

    [Fact]
    public async Task A_zip_that_lies_about_its_sizes_never_writes_past_the_cap()
    {
        var zeros = new byte[8 * 1024 * 1024];
        var lying = PatchZip(Zip(("zeros.bin", zeros)), size: 16);

        using var output = new MemoryStream();
        try
        {
            await SourcePackage.PackAsync(new MemoryStream(lying), output, _scratch, Limits, TestContext.Current.CancellationToken);
        }
        catch (Exception e) when (e is SourceRefusedException or SourceTooLargeException)
        {
        }

        Assert.True(output.Length <= Limits.MaxSourceBytes, $"{output.Length} bytes written");
        Assert.Empty(ScratchFiles());
    }

    [Fact]
    public async Task A_gzip_bomb_is_stopped_by_the_inflated_bytes()
    {
        var bomb = TarGz(w => w.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "zeros.bin") { DataStream = new MemoryStream(new byte[8 * 1024 * 1024]) }));
        Assert.True(bomb.Length < 256 * 1024, $"{bomb.Length} bytes");

        var error = await RefusedAsync<SourceTooLargeException>(bomb);

        Assert.True(error.IsUnpacked);
    }

    [Fact]
    public async Task An_upload_over_the_upload_cap_is_too_large_as_sent()
    {
        var random = new byte[512 * 1024];
        Random.Shared.NextBytes(random);
        var zip = Zip([("noise.bin", random)], null, CompressionLevel.NoCompression);

        var error = await RefusedAsync<SourceTooLargeException>(zip, Limits with { MaxUploadBytes = 256 * 1024 });

        Assert.False(error.IsUnpacked);
    }

    [Fact]
    public async Task Data_after_the_tar_end_is_refused_unless_it_is_zeros()
    {
        await RefusedAsync<SourceRefusedException>(TarGz(w => w.WriteEntry(File("a.js", "x")), trailer: Text("#!/bin/sh smuggled")));

        var padded = await PackAsync(TarGz(w => w.WriteEntry(File("a.js", "x")), trailer: new byte[4096]));
        Assert.Equal(["a.js"], padded.Files.Keys);
    }

    // ---- formats --------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("plain text that claims to be a zip")]
    [InlineData("")]
    [InlineData("P")]
    public async Task Anything_that_is_not_a_zip_or_a_gzip_by_its_first_bytes_is_refused(string text)
    {
        await RefusedAsync<SourceRefusedException>(Text(text));
    }

    [Fact]
    public async Task A_plain_tar_without_gzip_and_a_damaged_gzip_are_refused()
    {
        using var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            writer.WriteEntry(File("a.js", "x"));
        }

        await RefusedAsync<SourceRefusedException>(tar.ToArray());

        var damaged = TarGz(w => w.WriteEntry(File("a.js", "x")));
        Array.Fill(damaged, (byte)0x55, 10, damaged.Length - 10);
        await RefusedAsync<SourceRefusedException>(damaged);
    }

    [Fact]
    public async Task A_damaged_zip_is_refused()
    {
        var zip = Zip(("a.js", Text("hello hello hello hello")));
        Array.Fill(zip, (byte)0x55, 4, 30);

        await RefusedAsync<SourceRefusedException>(zip);
    }
}
