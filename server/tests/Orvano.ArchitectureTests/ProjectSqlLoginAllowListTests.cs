namespace Orvano.ArchitectureTests;

/// <summary>
/// Only the database startup code, the project provisioner, the migration applier and the SQL console may name the
/// project's SQL login (spec 0039, "Key invariants"): it is the one login that runs SQL text Orvano did not write.
/// </summary>
public sealed class ProjectSqlLoginAllowListTests
{
    private const string Symbol = "ProjectSqlLogin";

    private static readonly string[] AllowedFiles =
    [
        "server/src/Orvano.Infrastructure/Database/ProjectSqlLogin.cs",
        "server/src/Orvano.Infrastructure/Database/DatabaseServiceCollectionExtensions.cs",
        "server/src/Modules/Orvano.Modules.Projects/Provisioning/ProjectProvisioner.cs",
        "server/src/Modules/Orvano.Modules.Database/Changes/MigrationApplier.cs",
        // Spec 0094: a database create and delete make and drop its schema and SQL console login on the owner login.
        "server/src/Modules/Orvano.Modules.Database/Databases/DatabaseSchemas.cs",
        // Spec 0101, AC-2: startup takes the functions the login must never run away from everyone; it only reads their list.
        "server/src/Orvano.Infrastructure/Database/DatabaseGrants.cs",
        "server/tests/Orvano.ArchitectureTests/ProjectSqlLoginAllowListTests.cs",
        "server/tests/Orvano.ArchitectureTests/OwnerDataSourceAllowListTests.cs",
        "server/tests/Orvano.ArchitectureTests/StatementLimitAllowListTests.cs",
    ];

    // The SQL console's folder, and the integration tests that prove the login's walls.
    private static readonly string[] AllowedFolders =
    [
        "server/src/Modules/Orvano.Modules.Database/Sql/",
        "server/tests/Orvano.IntegrationTests/",
    ];

    private static readonly string[] SkippedFolders = ["bin", "obj", "node_modules", ".git"];

    [Fact]
    public void Only_allow_listed_files_mention_the_sql_login()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(root)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !AllowedFiles.Contains(path) && !AllowedFolders.Any(folder => path.StartsWith(folder, StringComparison.Ordinal)))
            .Where(path => File.ReadAllText(Path.Combine(root, path)).Contains(Symbol, StringComparison.Ordinal))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only the provisioner, the migration applier and the SQL console may use {Symbol} (spec 0039). Found it in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Fact]
    public void The_allow_list_points_at_files_that_exist()
    {
        // A renamed file must not silently leave a stale entry behind.
        var root = RepoProjects.FindRepoRoot();

        Assert.All(AllowedFiles, path => Assert.True(File.Exists(Path.Combine(root, path)), $"{path} is on the allow list but does not exist."));
    }

    private static IEnumerable<string> SourceFiles(string root)
    {
        var pending = new Stack<string>([Path.Combine(root, "server"), Path.Combine(root, "cli")]);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var sub in Directory.EnumerateDirectories(dir).Where(d => !SkippedFolders.Contains(Path.GetFileName(d))))
            {
                pending.Push(sub);
            }

            foreach (var file in Directory.EnumerateFiles(dir, "*.cs"))
            {
                yield return file;
            }
        }
    }
}
