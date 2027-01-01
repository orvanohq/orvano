using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// Npgsql stops a command after 30 seconds on its own, so a statement with a longer limit is made where its command waits
/// for the server (spec 0005, AC-12): tenant SQL by <c>TenantTransaction.Command</c>, and every other
/// <c>statement_timeout</c> by <c>StatementLimit</c>. Tests are not scanned.
/// </summary>
public sealed partial class StatementLimitAllowListTests
{
    // StatementLimit itself, the tenant transaction's one setup statement (which uses it), the SQL console's own login, whose
    // connections carry their own command timeout (spec 0039, AC-11), and two writers whose 10 seconds are below the default.
    private static readonly string[] Allowed =
    [
        "server/src/Orvano.Infrastructure/Database/StatementLimit.cs",
        "server/src/Orvano.Infrastructure/Database/TenantDatabase.cs",
        "server/src/Orvano.Infrastructure/Database/ProjectSqlLogin.cs",
        "server/src/Modules/Orvano.Modules.Database/Sql/SqlRunner.cs",
        "server/src/Modules/Orvano.Modules.Logs/Writing/TenantLogWriter.cs",
        "server/src/Modules/Orvano.Modules.Usage/Counting/UsageFlusher.cs",
    ];

    private static readonly string[] SkippedFolders = ["bin", "obj", "Migrations"];

    [Fact]
    public void Only_the_statement_limit_sets_a_statement_timeout()
    {
        var offenders = Sources().Where(f => !Allowed.Contains(f.Path, StringComparer.Ordinal) && SetsTimeout(f.Text)).Select(f => f.Path).ToList();

        Assert.True(offenders.Count == 0,
            $"Set a statement timeout with StatementLimit, which gives its commands the time too. Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Fact]
    public void Tenant_sql_is_made_by_its_transaction()
    {
        var offenders = Sources().Where(f => MakesPlainTenantCommand(f.Text)).Select(f => f.Path).ToList();

        Assert.True(offenders.Count == 0,
            $"Make a tenant statement with TenantTransaction.Command, never new NpgsqlCommand. Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Theory]
    [InlineData("\"SET LOCAL statement_timeout = '60s'\"")]
    [InlineData("\"SET statement_timeout = 5\"")]
    [InlineData("\"SELECT set_config('statement_timeout', $1, true)\"")]
    public void The_scan_catches_a_planted_timeout(string source) => Assert.True(SetsTimeout(source));

    [Theory]
    [InlineData("\"RESET statement_timeout\"")]
    [InlineData("/// The <c>statement_timeout</c> decides.")]
    public void The_scan_leaves_other_mentions_alone(string source) => Assert.False(SetsTimeout(source));

    [Theory]
    [InlineData("new NpgsqlCommand(sql, transaction.Connection, transaction.Transaction)")]
    [InlineData("new NpgsqlCommand(Sql, context.Transaction.Connection, context.Transaction.Transaction)")]
    public void The_scan_catches_a_planted_command(string source) => Assert.True(MakesPlainTenantCommand(source));

    [Theory]
    [InlineData("new NpgsqlCommand(sql, connection, transaction)")]
    [InlineData("new NpgsqlCommand(sql, context.Connection, context.Transaction)")]
    public void The_scan_leaves_a_platform_command_alone(string source) => Assert.False(MakesPlainTenantCommand(source));

    [Fact]
    public void The_allow_list_points_at_files_that_exist()
    {
        var root = RepoProjects.FindRepoRoot();
        Assert.All(Allowed, file => Assert.True(File.Exists(Path.Combine(root, file)), $"{file} is on the allow list but does not exist."));
    }

    private static bool SetsTimeout(string source) => TimeoutSetting().IsMatch(source);

    private static bool MakesPlainTenantCommand(string source) => PlainTenantCommand().IsMatch(source);

    private static IEnumerable<(string Path, string Text)> Sources()
    {
        var root = RepoProjects.FindRepoRoot();
        return SourceFiles(Path.Combine(root, "server", "src")).Select(path => (Path.GetRelativePath(root, path).Replace('\\', '/'), File.ReadAllText(path)));
    }

    private static IEnumerable<string> SourceFiles(string directory) =>
        Directory.EnumerateFiles(directory, "*.cs")
            .Concat(Directory.EnumerateDirectories(directory).Where(d => !SkippedFolders.Contains(Path.GetFileName(d))).SelectMany(SourceFiles));

    [GeneratedRegex(@"\bSET\s+(LOCAL\s+)?statement_timeout\b|['""]statement_timeout['""]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex TimeoutSetting();

    [GeneratedRegex(@"new\s+NpgsqlCommand\([^;]*transaction\.Connection,\s*[\w.]*\.Transaction\)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PlainTenantCommand();
}
