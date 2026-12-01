using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// <c>core.data_keys</c> carries <c>project_id</c> but has no project wall, because the instance key has no project and
/// the rewrap job reads every project (spec 0009, "Security model"). In return only the <c>Secrets</c> folder (plus the
/// core migrations and <c>CoreDbContext.cs</c>) may name it, and only the <c>Secrets</c> folder may use <c>AesGcm</c>.
/// Tests and docs are not scanned.
/// </summary>
public sealed partial class SecretsAllowListTests
{
    private const string SecretsFolder = "server/src/Orvano.Infrastructure/Secrets/";

    private static readonly string[] TableFolders = [SecretsFolder, "server/src/Orvano.Infrastructure/Core/Migrations/"];

    private static readonly string[] TableFiles = ["server/src/Orvano.Infrastructure/Core/CoreDbContext.cs"];

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    [Fact]
    public void Only_the_secrets_folder_names_the_data_keys_table()
    {
        var offenders = Offenders(path => TableFiles.Contains(path) || TableFolders.Any(f => path.StartsWith(f, StringComparison.Ordinal)), NamesDataKeys);

        Assert.True(offenders.Count == 0,
            $"Only the Secrets folder may name core.data_keys (spec 0009). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Fact]
    public void Only_the_secrets_folder_uses_aes_gcm()
    {
        var offenders = Offenders(path => path.StartsWith(SecretsFolder, StringComparison.Ordinal), UsesAesGcm);

        Assert.True(offenders.Count == 0,
            $"Only the Secrets folder may use AesGcm (spec 0009). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("const string Sql = \"SELECT * FROM core.data_keys WHERE id = $1\";")]
    [InlineData("var sql = \"DELETE FROM CORE.DATA_KEYS\";")]
    [InlineData("var sql = \"select id from core.\\\"data_keys\\\"\";")]
    [InlineData("modelBuilder.HasDefaultSchema(\"core\"); entity.ToTable(\"data_keys\");")]
    [InlineData("new NpgsqlCommand(\"SELECT 1 FROM core . data_keys\")")]
    public void The_scan_catches_a_planted_query(string source) => Assert.True(NamesDataKeys(source));

    [Theory]
    [InlineData("SELECT * FROM core.data_keys_archive")]
    [InlineData("entity.ToTable(\"data_keys\"); // in the billing schema")]
    [InlineData("var dataKeys = new List<DataKey>();")]
    public void The_scan_leaves_other_names_alone(string source) => Assert.False(NamesDataKeys(source));

    [Theory]
    [InlineData("using var aes = new AesGcm(key, 16);")]
    [InlineData("System.Security.Cryptography.AesGcm.IsSupported")]
    public void The_scan_catches_a_planted_aes_gcm(string source) => Assert.True(UsesAesGcm(source));

    [Fact]
    public void The_allow_list_points_at_folders_and_files_that_exist()
    {
        var root = RepoProjects.FindRepoRoot();
        Assert.All(TableFolders, folder => Assert.True(Directory.Exists(Path.Combine(root, folder)), $"{folder} is on the allow list but does not exist."));
        Assert.All(TableFiles, file => Assert.True(File.Exists(Path.Combine(root, file)), $"{file} is on the allow list but does not exist."));
    }

    internal static bool NamesDataKeys(string source) =>
        QualifiedName().IsMatch(source) || (CoreSchema().IsMatch(source) && BareName().IsMatch(source));

    internal static bool UsesAesGcm(string source) => AesGcmName().IsMatch(source);

    private static List<string> Offenders(Func<string, bool> allowed, Func<string, bool> breaks)
    {
        var root = RepoProjects.FindRepoRoot();
        return [.. SourceFiles(Path.Combine(root, "server", "src"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !allowed(path) && breaks(File.ReadAllText(Path.Combine(root, path))))];
    }

    private static IEnumerable<string> SourceFiles(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs"))
        {
            yield return file;
        }

        foreach (var sub in Directory.EnumerateDirectories(directory).Where(d => !SkippedFolders.Contains(Path.GetFileName(d))))
        {
            foreach (var file in SourceFiles(sub))
            {
                yield return file;
            }
        }
    }

    // core.data_keys, core."data_keys", core . data_keys: any case, never a longer name.
    [GeneratedRegex("""\bcore\s*\.\s*\\?"?data_keys\b(?!_)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedName();

    [GeneratedRegex("""["']core["']""", RegexOptions.CultureInvariant)]
    private static partial Regex CoreSchema();

    [GeneratedRegex("""["']data_keys["']""", RegexOptions.CultureInvariant)]
    private static partial Regex BareName();

    [GeneratedRegex("""\bAesGcm\b""", RegexOptions.CultureInvariant)]
    private static partial Regex AesGcmName();
}
