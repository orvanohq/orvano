using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// Tenant SQL for a request opens only through <c>ICallerDatabase</c> (spec 0030, AC-10): outside the files that define
/// and register it, only <c>CallerDatabase</c> and <c>MigrationApplier</c> name <c>ITenantDatabase</c>, so no handler
/// picks a project role or writes claims itself. Tests are not scanned.
/// </summary>
public sealed partial class TenantAccessAllowListTests
{
    private static readonly string[] Allowed =
    [
        "server/src/Orvano.Infrastructure/Database/TenantDatabase.cs",
        "server/src/Orvano.Infrastructure/Database/DatabaseServiceCollectionExtensions.cs",
        "server/src/Orvano.Infrastructure/Permissions/CallerDatabase.cs",
        "server/src/Modules/Orvano.Modules.Database/Changes/MigrationApplier.cs",
    ];

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    [Fact]
    public void Only_the_caller_runner_and_the_migration_applier_open_tenant_transactions()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(Path.Combine(root, "server", "src"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !Allowed.Contains(path, StringComparer.Ordinal) && NamesTenantDatabase(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Open tenant SQL through ICallerDatabase (spec 0030); only CallerDatabase and MigrationApplier use ITenantDatabase. Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("internal sealed class Rows(ITenantDatabase tenants)")]
    [InlineData("provider.GetRequiredService<ITenantDatabase>()")]
    [InlineData("Orvano.Infrastructure.Database.ITenantDatabase database")]
    public void The_scan_catches_a_planted_use(string source) => Assert.True(NamesTenantDatabase(source));

    [Theory]
    [InlineData("ICallerDatabase database")]
    [InlineData("var tenantDatabase = 1;")]
    public void The_scan_leaves_other_names_alone(string source) => Assert.False(NamesTenantDatabase(source));

    [Fact]
    public void The_allow_list_points_at_files_that_exist()
    {
        var root = RepoProjects.FindRepoRoot();
        Assert.All(Allowed, file => Assert.True(File.Exists(Path.Combine(root, file)), $"{file} is on the allow list but does not exist."));
    }

    internal static bool NamesTenantDatabase(string source) => TenantDatabaseUse().IsMatch(source);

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

    [GeneratedRegex(@"\bITenantDatabase\b", RegexOptions.CultureInvariant)]
    private static partial Regex TenantDatabaseUse();
}
