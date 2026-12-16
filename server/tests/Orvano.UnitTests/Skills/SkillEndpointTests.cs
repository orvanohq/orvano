using Orvano.Modules.Ai.Mcp;
using Orvano.Modules.Ai.Skills;
using Orvano.Wire.Mcp;
using Orvano.Wire.Skills;

namespace Orvano.UnitTests.Skills;

/// <summary>Spec 0078, AC-19, AC-21 and AC-22: the fixed texts beside the skill operations and resources.</summary>
public sealed class SkillEndpointTests
{
    private static readonly SkillPack Pack = new SkillCatalog().Pack;

    // covers: AC-19
    [Fact]
    public void The_tool_text_names_every_skill_and_fits_the_tool_limits()
    {
        var listed = SkillEndpoints.GetTool.Split("Skills: ")[1].Split(". Pass name.")[0].Split(", ");
        Assert.Equal(Pack.Skills.Select(s => s.Name).Order(StringComparer.Ordinal), listed.Order(StringComparer.Ordinal));
        Assert.Equal("orvano-quickstart", listed[0]);
        Assert.InRange(SkillEndpoints.GetTool.Length, McpTools.MinDescriptionLength, McpTools.MaxDescriptionLength);
        Assert.InRange(SkillEndpoints.GetTitle.Length, 1, McpTools.MaxTitleLength);
    }

    // covers: AC-22
    [Fact]
    public void The_instructions_point_to_get_skill_within_their_limit()
    {
        Assert.EndsWith(
            "Read orvano://project/config and orvano://databases for context, read the skill for the job with get_skill (start with orvano-quickstart), and call search_docs for how to questions.",
            McpServerSetup.Instructions,
            StringComparison.Ordinal);
        Assert.Equal(949, McpServerSetup.Instructions.Length);
        Assert.Contains("get_skill", McpPrompts.MentionedTools);
    }

    // covers: AC-21
    [Theory]
    [InlineData("orvano://skills/orvano-realtime", true, "orvano-realtime")]
    [InlineData("orvano://skills/orvano-realtime#top", true, "orvano-realtime")]
    [InlineData("orvano://skills/orvano%2Drealtime", true, "orvano-realtime")]
    [InlineData("orvano://skills/", false, null)]
    [InlineData("orvano://skills/orvano-realtime?x=1", false, null)]
    [InlineData("ORVANO://skills/orvano-realtime", false, null)]
    [InlineData("orvano://skills/%zz", false, null)]
    public void A_skill_uri_parses_like_a_docs_uri(string uri, bool ok, string? name)
    {
        Assert.Equal(ok, McpResourceUri.TryParse(uri, out var parsed));
        if (ok)
        {
            Assert.Equal(McpResourceKind.Skill, parsed.Kind);
            Assert.Equal(name, parsed.Slug);
        }
    }

    // covers: AC-21
    [Fact]
    public void A_skill_entry_and_the_missing_message()
    {
        var entry = McpResources.Skill("orvano-email", "Use when you send email.");
        Assert.Equal(new McpResourceEntry("orvano://skills/orvano-email", "orvano-email", "Orvano skill orvano-email", "Use when you send email.", "text/markdown"), entry);
        Assert.Equal("No skill orvano-nope. Call get_skill's description or resources/list for the names.", McpResources.MissingSkillMessage("orvano-nope"));
        Assert.Equal("No skill with that name. Call get_skill's description or resources/list for the names.", McpResources.MissingSkillMessage("../etc"));
        Assert.Equal("orvano://skills/{name}", McpResources.SkillsTemplate);
    }
}
