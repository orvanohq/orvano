using System.Formats.Tar;
using Orvano.Contracts;
using Orvano.Modules.Backups.Restore;
using Orvano.Wire.Sandbox;

namespace Orvano.UnitTests;

/// <summary>What a restore reads from a file archive is bounded, like every other archive Orvano reads (spec 0092, AC-15).</summary>
public sealed class ArchiveRestoreTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("orvano-archive-restore-").FullName;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task An_entry_whose_metadata_is_over_the_cap_is_refused_and_writes_nothing()
    {
        var root = new Root(_folder);
        var archive = await ArchiveAsync(SourceTarReader.MaxMetadataBytes + 1);

        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveRestore.CheckAsync(root, new MemoryStream(archive), Cancel));
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveRestore.ExtractAsync(root, new MemoryStream(archive), Cancel));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_folder));
    }

    [Fact]
    public async Task Files_and_empty_files_come_back_with_their_bytes_and_time()
    {
        var root = new Root(_folder);
        var archive = await ArchiveAsync(1000);

        await ArchiveRestore.CheckAsync(root, new MemoryStream(archive), Cancel);
        await ArchiveRestore.ExtractAsync(root, new MemoryStream(archive), Cancel);

        Assert.Equal(new string('a', 70_000), await File.ReadAllTextAsync(Path.Combine(_folder, "p1", "first"), Cancel));
        Assert.Equal("", await File.ReadAllTextAsync(Path.Combine(_folder, "p1", "empty"), Cancel));
        Assert.Equal("last", await File.ReadAllTextAsync(Path.Combine(_folder, "p2", "last"), Cancel));
        Assert.Equal(Written, File.GetLastWriteTimeUtc(Path.Combine(_folder, "p2", "last")));
    }

    private static DateTime Written { get; } = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private static async Task<byte[]> ArchiveAsync(int comment)
    {
        using var output = new MemoryStream();
        await using (var writer = new TarWriter(output, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (name, text) in new[] { ("p1/first", new string('a', 70_000)), ("p1/empty", ""), ("p2/last", "last") })
            {
                await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, name, [new("comment", new string('c', comment))])
                {
                    DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)),
                    ModificationTime = Written,
                }, Cancel);
            }
        }

        return output.ToArray();
    }

    private sealed class Root(string path) : IBackedUpRoot
    {
        public string Role => "storage";

        public string Path => path;

        public IReadOnlyList<string> Excluded => ["tmp"];
    }
}
