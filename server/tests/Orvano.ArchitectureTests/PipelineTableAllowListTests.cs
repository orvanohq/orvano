using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// The pipeline tables carry <c>project_id</c> but have no project wall, because the worker reads every project (spec
/// 0008, "Security model"). In return only the pipeline's own folders may name them: a later feature that shows these
/// rows to a caller must filter by project in its own code and add its own test, and then join this list.
/// </summary>
public sealed partial class PipelineTableAllowListTests
{
    private static readonly string[] AllowedFolders =
    [
        "server/src/Orvano.Infrastructure/Events/",
        "server/src/Orvano.Infrastructure/Jobs/",
        "server/src/Orvano.Infrastructure/Scheduling/",
        "server/src/Orvano.Infrastructure/Pipeline/",
        "server/src/Orvano.Infrastructure/Core/Migrations/",
    ];

    private static readonly string[] AllowedFiles = ["server/src/Orvano.Infrastructure/Core/CoreDbContext.cs"];

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    [Fact]
    public void Only_the_pipeline_names_its_tables()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(Path.Combine(root, "server", "src"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !IsAllowed(path) && NamesPipelineTable(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only the pipeline may name core.events, core.event_log_state, core.event_cursors, core.dead_events, core.jobs or core.schedules (spec 0008). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("const string Sql = \"SELECT * FROM core.jobs WHERE id = $1\";")]
    [InlineData("var sql = \"DELETE FROM CORE.EVENTS\";")]
    [InlineData("var sql = \"select position from core.\\\"event_cursors\\\"\";")]
    [InlineData("modelBuilder.HasDefaultSchema(\"core\"); entity.ToTable(\"schedules\");")]
    [InlineData("new NpgsqlCommand(\"SELECT 1 FROM core . dead_events\")")]
    public void The_scan_catches_a_planted_query(string source) => Assert.True(NamesPipelineTable(source));

    [Theory]
    [InlineData("INSERT INTO core.outbox_events (id) VALUES ($1)")]
    [InlineData("SELECT * FROM core.events_archive")]
    [InlineData("entity.ToTable(\"jobs\"); // in the projects schema")]
    [InlineData("var jobs = new List<Job>();")]
    public void The_scan_leaves_the_outbox_and_other_names_alone(string source) => Assert.False(NamesPipelineTable(source));

    [Fact]
    public void The_allow_list_points_at_folders_and_files_that_exist()
    {
        var root = RepoProjects.FindRepoRoot();
        Assert.All(AllowedFolders, folder => Assert.True(Directory.Exists(Path.Combine(root, folder)), $"{folder} is on the allow list but does not exist."));
        Assert.All(AllowedFiles, file => Assert.True(File.Exists(Path.Combine(root, file)), $"{file} is on the allow list but does not exist."));
    }

    internal static bool NamesPipelineTable(string source) =>
        QualifiedName().IsMatch(source) || (CoreSchema().IsMatch(source) && BareName().IsMatch(source));

    private static bool IsAllowed(string path) =>
        AllowedFiles.Contains(path) || AllowedFolders.Any(folder => path.StartsWith(folder, StringComparison.Ordinal));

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

    // core.events, core."jobs", core . schedules: any case, never core.outbox_events or a longer name.
    [GeneratedRegex("""\bcore\s*\.\s*\\?"?(events|event_log_state|event_cursors|dead_events|jobs|schedules)\b(?!_)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedName();

    // A statement about the core schema, by its literal name.
    [GeneratedRegex("""["']core["']""", RegexOptions.CultureInvariant)]
    private static partial Regex CoreSchema();

    // The bare table name as a string literal, such as ToTable("jobs").
    [GeneratedRegex("""["'](events|event_log_state|event_cursors|dead_events|jobs|schedules)["']""", RegexOptions.CultureInvariant)]
    private static partial Regex BareName();
}
