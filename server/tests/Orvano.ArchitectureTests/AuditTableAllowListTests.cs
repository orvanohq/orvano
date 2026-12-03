using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// <c>core.audit_events</c> carries <c>project_id</c> but has no project wall, because admins read the log across every
/// project (spec 0014, "Security model"). In return only the <c>Audit</c> folder, the writer, the core migrations and
/// <c>CoreDbContext.cs</c> may name it, so no later feature can leak rows by accident. Any case, quoted or not, with or
/// without the schema. Tests and docs are not scanned.
/// </summary>
public sealed partial class AuditTableAllowListTests
{
    private static readonly string[] Folders =
    [
        "server/src/Orvano.Infrastructure/Audit/",
        "server/src/Orvano.Infrastructure/Core/Migrations/",
    ];

    private static readonly string[] Files =
    [
        "server/src/Orvano.Infrastructure/Core/Writers.cs",
        "server/src/Orvano.Infrastructure/Core/CoreDbContext.cs",
    ];

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    [Fact]
    public void Only_the_audit_folder_names_the_audit_table()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(Path.Combine(root, "server", "src"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !Files.Contains(path) && !Folders.Any(f => path.StartsWith(f, StringComparison.Ordinal)))
            .Where(path => NamesAuditTable(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only the Audit folder may name core.audit_events (spec 0014). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("const string Sql = \"SELECT * FROM core.audit_events WHERE id = $1\";")]
    [InlineData("var sql = \"DELETE FROM CORE.AUDIT_EVENTS\";")]
    [InlineData("var sql = \"select id from core.\\\"audit_events\\\"\";")]
    [InlineData("var sql = \"SELECT count(*) FROM audit_events\";")]
    [InlineData("modelBuilder.HasDefaultSchema(\"core\"); entity.ToTable(\"audit_events\");")]
    [InlineData("new NpgsqlCommand(\"SELECT 1 FROM core . audit_events\")")]
    public void The_scan_catches_a_planted_query(string source) => Assert.True(NamesAuditTable(source));

    [Theory]
    [InlineData("SELECT * FROM core.audit_events_archive")]
    [InlineData("SELECT core.trim_audit_events($1, $2)")]
    [InlineData("var auditEvents = new List<AuditEvent>();")]
    [InlineData("services.AddOrvanoAudit();")]
    public void The_scan_leaves_other_names_alone(string source) => Assert.False(NamesAuditTable(source));

    [Fact]
    public void The_allow_list_points_at_folders_and_files_that_exist()
    {
        var root = RepoProjects.FindRepoRoot();
        Assert.All(Folders, folder => Assert.True(Directory.Exists(Path.Combine(root, folder)), $"{folder} is on the allow list but does not exist."));
        Assert.All(Files, file => Assert.True(File.Exists(Path.Combine(root, file)), $"{file} is on the allow list but does not exist."));
    }

    internal static bool NamesAuditTable(string source) => TableName().IsMatch(source);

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

    // audit_events as a whole word, never part of a longer name such as trim_audit_events or audit_events_archive.
    [GeneratedRegex("""(?<![A-Za-z0-9_])audit_events(?![A-Za-z0-9_])""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TableName();
}
