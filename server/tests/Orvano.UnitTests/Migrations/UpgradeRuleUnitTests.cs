using Orvano.Infrastructure.Database;
using Orvano.Wire.Versions;

namespace Orvano.UnitTests.Migrations;

/// <summary>The version rule (spec 0095, AC-9) and the migration path rule (AC-7), with no database.</summary>
public sealed class UpgradeRuleUnitTests
{
    [Theory]
    [InlineData("0.4.0-alpha.2", "0.4.0-alpha.10")]
    [InlineData("0.4.0-alpha.10", "0.4.0-beta.1")]
    [InlineData("0.4.0-beta.1", "0.4.0")]
    [InlineData("0.4.0", "0.4.1")]
    [InlineData("0.9.9", "0.10.0")]
    [InlineData("0.4.0-alpha", "0.4.0-alpha.1")]
    [InlineData("0.4.0-1", "0.4.0-alpha")]
    [InlineData("1.0.0-rc.1", "v1.0.0")]
    public void Versions_order_by_SemVer_precedence(string lower, string higher)
    {
        Assert.True(ReleaseVersion.Parse(lower) < ReleaseVersion.Parse(higher));
        Assert.True(ReleaseVersion.Compare(higher, lower) > 0);
    }

    [Fact]
    public void Build_metadata_and_a_leading_v_are_ignored()
    {
        Assert.Equal(ReleaseVersion.Parse("0.4.0+abc"), ReleaseVersion.Parse("v0.4.0"));
        Assert.Equal("0.4.0-beta.1", ReleaseVersion.Parse("v0.4.0-beta.1+sha.1").ToString());
    }

    [Theory]
    [InlineData("0.3.0-dev", true)]
    [InlineData("0.3.0-dev.1", true)]
    [InlineData("0.3.0-devx", false)]
    [InlineData("0.3.0-ut.1", false)]
    [InlineData("0.3.0-Dev", false)]
    [InlineData("0.3.0", false)]
    public void A_development_build_has_dev_as_its_first_identifier(string text, bool development) =>
        Assert.Equal(development, ReleaseVersion.Parse(text).IsDevelopment);

    [Theory]
    [InlineData("")]
    [InlineData("1.2")]
    [InlineData("01.2.3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3-a..b")]
    [InlineData("1.2.3-01")]
    [InlineData("vv1.2.3")]
    [InlineData("1.2.3 ")]
    public void Malformed_versions_do_not_parse(string text) => Assert.Null(ReleaseVersion.TryParse(text));

    [Fact]
    public void The_path_rule_names_each_state()
    {
        string[] known = ["1_a", "2_b"];
        Assert.Equal(MigrationStates.UpToDate, MigrationPath.Classify([("core", known, ["1_a", "2_b"])]).State);
        Assert.Equal(MigrationStates.Pending, MigrationPath.Classify([("core", known, ["1_a"]), ("auth", ["1_x"], [])]).State);
        var newer = MigrationPath.Classify([("core", known, ["1_a", "2_b", "3_c"])]);
        Assert.Equal(MigrationStates.NewerDatabase, newer.State);
        Assert.Equal(["core"], newer.UnknownSchemas);
        var rebuilt = MigrationPath.Classify([("core", known, []), ("backups", ["2_new"], ["1_old"])]);
        Assert.Equal(MigrationStates.BaselineChanged, rebuilt.State);
        Assert.False(rebuilt.CanMigrate);
        Assert.Contains("backups", MigrationPathException.Describe(rebuilt), StringComparison.Ordinal);
        Assert.Equal(3, MigrationPath.Classify([("core", known, []), ("auth", ["1_x"], [])]).PendingCount);
    }

    [Fact]
    public void A_manifest_is_checked_by_its_newest_migration_per_schema()
    {
        (string, IReadOnlyCollection<string>)[] known = [("core", ["1_a", "2_b"]), ("backups", ["2_new"])];
        Assert.True(MigrationPath.ClassifyNewest(known, new Dictionary<string, string> { ["core"] = "1_a", ["backups"] = "2_new" }).CanMigrate);
        Assert.Equal(MigrationStates.BaselineChanged,
            MigrationPath.ClassifyNewest(known, new Dictionary<string, string> { ["core"] = "2_b", ["backups"] = "1_old" }).State);
    }
}
