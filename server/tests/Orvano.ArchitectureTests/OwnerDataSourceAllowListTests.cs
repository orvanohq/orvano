namespace Orvano.ArchitectureTests;

/// <summary>
/// Only the startup steps, the project provisioner, the log partitions (spec 0065) and the project rows restore (spec 0092) may use the owner login (spec 0005,
/// AC-6, "Allow list for OwnerDataSource"). Every other query runs as the app login, which is what makes row level security a real wall.
/// </summary>
public sealed class OwnerDataSourceAllowListTests
{
    private const string Symbol = "OwnerDataSource";

    private static readonly string[] AllowedFiles =
    [
        "server/src/Orvano.Infrastructure/Database/OwnerDataSource.cs",
        "server/src/Orvano.Infrastructure/Database/DatabaseServiceCollectionExtensions.cs",
        "server/src/Orvano.Infrastructure/Database/DatabaseBootstrapService.cs",
        "server/src/Orvano.Infrastructure/Database/AppLoginEnsurer.cs",
        "server/src/Orvano.Infrastructure/Database/MigrationRunner.cs",
        "server/src/Orvano.Infrastructure/Database/DatabaseStartup.cs",
        "server/src/Orvano.Infrastructure/Database/ProjectSqlLogin.cs",
        "server/src/Orvano.Infrastructure/Database/BackupDatabase.cs",
        "server/src/Modules/Orvano.Modules.Projects/Provisioning/ProjectProvisioner.cs",
        "server/src/Modules/Orvano.Modules.Logs/Partitions/LogPartitions.cs",
        "server/src/Modules/Orvano.Modules.Database/Backups/ProjectRowsRestore.cs",
        // Spec 0094: a database create and delete make and drop its schema and SQL console login on the owner login.
        "server/src/Modules/Orvano.Modules.Database/Databases/DatabaseSchemas.cs",
        "server/tests/Orvano.ArchitectureTests/OwnerDataSourceAllowListTests.cs",
        "server/tests/Orvano.ArchitectureTests/ProjectSqlLoginAllowListTests.cs",
    ];

    // The integration test helpers.
    private const string AllowedFolder = "server/tests/Orvano.IntegrationTests/Support/";

    private static readonly string[] SkippedFolders = ["bin", "obj", "node_modules", ".git"];

    [Fact]
    public void Only_allow_listed_files_mention_the_owner_data_source()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(root)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !AllowedFiles.Contains(path) && !path.StartsWith(AllowedFolder, StringComparison.Ordinal))
            .Where(path => File.ReadAllText(Path.Combine(root, path)).Contains(Symbol, StringComparison.Ordinal))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only the startup steps and the project provisioner may use {Symbol} (spec 0005). Found it in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Fact]
    public void The_allow_list_points_at_files_that_exist()
    {
        // A renamed file must not silently leave a stale entry behind. MigrationRunner is allowed but takes the
        // owner connection from the bootstrap, so it does not name the type today.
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
