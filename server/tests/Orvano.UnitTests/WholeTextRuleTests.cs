using System.Reflection;
using Orvano.Modules.Database.Changes;
using Orvano.Modules.Email.Topics;
using Orvano.Modules.Functions.Functions;
using Orvano.Modules.Functions.Secrets;
using Orvano.Modules.Sites.Sites;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Files;
using Orvano.Wire.Mcp;
using Orvano.Wire.Sandbox;
using Orvano.Wire.Skills;

namespace Orvano.UnitTests;

/// <summary>A name rule covers the whole text: a last line feed is refused like any other character off the rule.</summary>
public sealed class WholeTextRuleTests
{
    [Fact]
    public void A_name_with_a_last_line_feed_is_refused()
    {
        (string Rule, Func<string, bool> Check, string Good)[] rules =
        [
            ("table and column", SqlText.IsName, "posts"),
            ("bucket", BucketLimits.IsWellFormed, "avatars"),
            ("media type", MimeTypes.IsWellFormed, "image/png"),
            ("allow list entry", MimeTypes.IsAllowListEntry, "image/*"),
            ("topic", TopicRules.IsKey, "news"),
            ("function", FunctionName.IsValid, "hello"),
            ("secret", SecretName.IsValid, "API_KEY"),
            ("site", SiteNames.IsValid, "shop"),
            ("skill", SkillNames.IsValid, "orvano-auth"),
            ("database", McpResources.IsDatabaseName, "default"),
            ("docs page", McpResources.IsSlug, "start/quickstart"),
            ("build", SandboxNames.IsBuildId, "fbl_1"),
        ];

        Assert.All(rules, rule => Assert.True(rule.Check(rule.Good), rule.Rule));
        Assert.Empty(rules.Where(rule => rule.Check(rule.Good + "\n")).Select(rule => rule.Rule));
    }

    // The contract and the checks share one text, so the exported form stays plain ECMA 262.
    [Theory]
    [InlineData(typeof(SqlText), "NamePattern", "^[a-z][a-z0-9_]{0,62}$")]
    [InlineData(typeof(FunctionName), "Pattern", "^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$")]
    [InlineData(typeof(SecretName), "Pattern", "^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
    [InlineData(typeof(SiteNames), "Pattern", "^[a-z0-9](?:[a-z0-9-]{0,28}[a-z0-9])?$")]
    [InlineData(typeof(SkillNames), "Pattern", "^orvano-[a-z0-9]+(-[a-z0-9]+)*$")]
    [InlineData(typeof(McpResources), "DatabaseNamePattern", "^[a-z][a-z0-9_]{0,31}$")]
    [InlineData(typeof(McpResources), "SlugPattern", "^[a-z0-9][a-z0-9-]*(/[a-z0-9][a-z0-9-]*)*$")]
    public void An_exported_pattern_keeps_its_text(Type type, string constant, string text) =>
        Assert.Equal(text, type.GetField(constant, BindingFlags.Public | BindingFlags.Static)!.GetRawConstantValue());
}
