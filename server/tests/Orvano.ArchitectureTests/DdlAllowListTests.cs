using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// A project's DDL runs only from <c>MigrationApplier</c> (spec 0028, AC-16): it is the one module file that opens a
/// tenant transaction with <c>TenantAccess.Bypass</c>, under the project's owner role. Every other module file stays on
/// rules access. Infrastructure, which defines the enum and the tenant database, is not scanned; tests and docs neither.
/// </summary>
public sealed partial class DdlAllowListTests
{
    private static readonly string[] Allowed =
    [
        "server/src/Modules/Orvano.Modules.Database/Changes/MigrationApplier.cs",
    ];

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    [Fact]
    public void Only_the_migration_applier_opens_a_bypass_tenant_transaction()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(Path.Combine(root, "server", "src", "Modules"))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !Allowed.Contains(path, StringComparer.Ordinal) && NamesBypass(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only MigrationApplier may use TenantAccess.Bypass (spec 0028). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("await tenants.BeginAsync(project, TenantAccess.Bypass, null, ct);")]
    [InlineData("var access = TenantAccess . Bypass;")]
    [InlineData("using static Orvano.Infrastructure.Database.TenantAccess;")]
    public void The_scan_catches_a_planted_use(string source) => Assert.True(NamesBypass(source));

    [Theory]
    [InlineData("await tenants.BeginAsync(project, TenantAccess.Rules, null, ct);")]
    [InlineData("var bypass = options.BypassCache;")]
    public void The_scan_leaves_other_names_alone(string source) => Assert.False(NamesBypass(source));

    [Fact]
    public void The_allow_list_points_at_files_that_exist()
    {
        var root = RepoProjects.FindRepoRoot();
        Assert.All(Allowed, file => Assert.True(File.Exists(Path.Combine(root, file)), $"{file} is on the allow list but does not exist."));
    }

    internal static bool NamesBypass(string source) => BypassUse().IsMatch(source) || StaticImport().IsMatch(source);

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

    [GeneratedRegex(@"\bTenantAccess\s*\.\s*Bypass\b", RegexOptions.CultureInvariant)]
    private static partial Regex BypassUse();

    [GeneratedRegex(@"using\s+static\s+[\w.]*\bTenantAccess\s*;", RegexOptions.CultureInvariant)]
    private static partial Regex StaticImport();
}
