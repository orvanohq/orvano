using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// Only <c>SiteFiles</c> builds a path under <c>Sites:RootPath</c> (spec 0076, AC-5 and AC-7), and only from typed IDs and
/// a checked digest, so no path from an archive ever names a file on disk. In the Sites module only <c>Files/</c> and the
/// cleanup jobs (which walk the folders <c>SiteFiles</c> names) may touch the file system: no <c>Path.Combine</c>,
/// <c>Path.Join</c>, <c>File.</c>, <c>Directory.</c> or <c>new FileStream</c> anywhere else.
/// </summary>
public sealed partial class SiteFilesAllowListTests
{
    private const string Module = "server/src/Modules/Orvano.Modules.Sites/";

    private static readonly string[] Allowed = [Module + "Files/", Module + "Cleanup/"];

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    [Fact]
    public void Only_the_files_and_cleanup_folders_touch_the_disk()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = Directory.EnumerateFiles(Path.Combine(root, Module), "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.Split('/').Any(SkippedFolders.Contains))
            .Where(path => !Allowed.Any(a => path.StartsWith(a, StringComparison.Ordinal)) && TouchesDisk(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only the Sites module's Files and Cleanup folders may build paths or touch the disk (spec 0076, AC-7); go through SiteFiles. Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("var path = Path.Combine(root, entry.FullName);")]
    [InlineData("File.WriteAllBytes(target, bytes);")]
    [InlineData("System.IO.Directory.CreateDirectory(folder);")]
    [InlineData("await using var stream = new FileStream(path, FileMode.Create);")]
    [InlineData("var joined = Path.Join(a, b);")]
    public void The_scan_catches_a_planted_call(string source) => Assert.True(TouchesDisk(source));

    [Theory]
    [InlineData("var (path, copy) = files.CreateTemp(\"zip\");")]
    [InlineData("SiteFiles.TryDelete(path);")]
    [InlineData("FileStream? temp = null;")]
    [InlineData("var name = Path.GetFileName(entry);")]
    public void The_scan_leaves_other_calls_alone(string source) => Assert.False(TouchesDisk(source));

    [Fact]
    public void The_allow_list_points_at_folders_that_exist()
    {
        var root = RepoProjects.FindRepoRoot();
        Assert.All(Allowed, folder => Assert.True(Directory.Exists(Path.Combine(root, folder)), $"{folder} is on the allow list but does not exist."));
    }

    internal static bool TouchesDisk(string source) => DiskCall().IsMatch(source);

    [GeneratedRegex(@"(?<![\w.])(?:System\.IO\.)?(?:Path\.(?:Combine|Join)\b|File\.|Directory\.)|\bnew\s+FileStream\b", RegexOptions.CultureInvariant)]
    private static partial Regex DiskCall();
}
