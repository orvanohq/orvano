using Orvano.Contracts;
using Orvano.Modules.Backups.Engine;
using Orvano.Modules.Backups.Targets;

namespace Orvano.UnitTests;

/// <summary>The parts of a backup file's multipart upload (spec 0092, AC-4) and the estimate that chooses them.</summary>
public sealed class BackupPartPlanTests
{
    private const long MiB = 1024 * 1024;
    private const long GiB = 1024 * MiB;
    private const long TiB = 1024 * GiB;

    [Theory]
    [InlineData(0)]
    [InlineData(156 * GiB + GiB)]
    [InlineData(TiB)]
    [InlineData(5 * TiB)]
    public void A_file_of_the_expected_size_fits_in_parts_of_one_size(long expected)
    {
        var plan = PartPlan.For(expected);
        var sizes = Enumerable.Range(1, PartPlan.MaxParts).Select(n => (long)plan.SizeOf(n)).ToList();

        Assert.All(sizes, size => Assert.InRange(size, 5 * MiB, 5 * GiB));
        Assert.True(sizes.Sum() >= expected, $"{sizes.Sum() / GiB} GiB");

        // Cloudflare R2 refuses an upload whose parts differ, the last one aside.
        var needed = (int)((expected + sizes[0] - 1) / sizes[0]);
        Assert.All(sizes.Take(needed), size => Assert.Equal(sizes[0], size));
    }

    [Fact]
    public void A_file_far_larger_than_expected_still_fits()
    {
        var sizes = Enumerable.Range(1, PartPlan.MaxParts).Select(n => (long)PartPlan.For(0).SizeOf(n)).ToList();

        Assert.True(sizes.Sum() >= TiB, $"{sizes.Sum() / GiB} GiB");
        Assert.Equal(sizes.Order(), sizes);
    }

    [Theory]
    [InlineData(0, 16)]
    [InlineData(125 * GiB, 16)]
    [InlineData(125 * GiB + 1, 17)]
    [InlineData(TiB, 132)]
    [InlineData(5 * TiB, 656)]
    public void The_memory_of_an_upload_is_one_part(long expected, int mebibytes) =>
        Assert.Equal(mebibytes * MiB, PartPlan.For(expected).SizeOf(1));

    [Fact]
    public async Task A_folder_measures_at_least_as_large_as_its_archive_and_an_empty_one_as_nothing()
    {
        var cancel = TestContext.Current.CancellationToken;
        var folder = Path.Combine(Path.GetTempPath(), "orvano-measure-tests", Guid.NewGuid().ToString("N"));
        var root = new Root(folder + "/");
        try
        {
            Assert.Null(FolderArchive.Measure(root, cancel));
            Directory.CreateDirectory(Path.Combine(folder, "projects"));
            Directory.CreateDirectory(Path.Combine(folder, "tmp"));
            await File.WriteAllTextAsync(Path.Combine(folder, "tmp", "left-out"), "x", cancel);
            Assert.Null(FolderArchive.Measure(root, cancel));

            var deep = Path.Combine(folder, "projects", new string('d', 200), new string('e', 200));
            Directory.CreateDirectory(deep);
            for (var i = 0; i < 20; i++)
            {
                await File.WriteAllBytesAsync(Path.Combine(deep, new string('f', 200) + i), new byte[i * 100], cancel);
            }

            using var archive = new MemoryStream();
            await FolderArchive.WriteAsync(root, archive, cancel);
            Assert.InRange(FolderArchive.Measure(root, cancel)!.Value, archive.Length, 2 * archive.Length);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    private sealed class Root(string path) : IBackedUpRoot
    {
        public string Role => "storage";

        public string Path => path;

        public IReadOnlyList<string> Excluded => ["tmp"];
    }
}
