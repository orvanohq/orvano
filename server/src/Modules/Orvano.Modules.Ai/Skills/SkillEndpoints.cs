using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Ai.Mcp;
using Orvano.Wire.Skills;

namespace Orvano.Modules.Ai.Skills;

/// <summary>One Orvano skill in short.</summary>
/// <param name="Name">The skill's name, such as <c>orvano-quickstart</c>.</param>
/// <param name="Description">What the skill does and when an agent should use it.</param>
/// <param name="Uri">The skill's MCP resource URI, <c>orvano://skills/&lt;name&gt;</c>.</param>
internal sealed record SkillSummary(string Name, string Description, string Uri);

/// <summary>Every skill built into this server.</summary>
/// <param name="Version">This server's version; the skills show its SDK calls.</param>
/// <param name="Data">The skills, in name order.</param>
internal sealed record SkillList(string Version, IReadOnlyList<SkillSummary> Data);

/// <summary>One Orvano skill as Markdown.</summary>
/// <param name="Name">The skill's name.</param>
/// <param name="Description">What the skill does and when an agent should use it.</param>
/// <param name="Uri">The skill's MCP resource URI.</param>
/// <param name="Version">This server's version; the skill shows its SDK calls.</param>
/// <param name="Markdown">The skill's whole <c>SKILL.md</c>, front matter included, exactly as it ships.</param>
internal sealed record Skill(string Name, string Description, string Uri, string Version, string Markdown);

/// <summary>The skills built into the Ai module from the repo's <c>skills/</c> folder (spec 0078, AC-8, AC-9).</summary>
internal sealed class SkillCatalog
{
    private readonly Lazy<SkillPack> _pack = new(() => SkillPack.FromAssembly(typeof(SkillCatalog).Assembly));

    public SkillPack Pack => _pack.Value;
}

/// <summary>
/// The skill operations (spec 0078, AC-18, AC-19): <c>skill.list</c> and <c>skill.get</c> (the MCP tool <c>get_skill</c>),
/// over the skills built into this server. They read nothing else and write nothing.
/// </summary>
internal static class SkillEndpoints
{
    /// <summary>The <c>get_skill</c> tool's description (spec 0078, "Tool text"); a test checks it names every skill.</summary>
    public const string GetTool = """
        Read an Orvano skill: step by step instructions for one job, with the exact SDK calls, common mistakes and a checklist to run before you finish. Read orvano-quickstart first. Skills: orvano-quickstart, orvano-auth-nextjs, orvano-auth-flutter, orvano-schema-design, orvano-permissions, orvano-storage-uploads, orvano-realtime, orvano-functions, orvano-deploy-site, orvano-email, orvano-debugging. Pass name. The skill matches this server's version.
        """;

    /// <summary>The <c>get_skill</c> tool's title.</summary>
    public const string GetTitle = "Read an Orvano skill";

    public static void Map(RouteGroupBuilder skills)
    {
        skills.MapGet("", List)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents()
            .WithName("skill.list")
            .WithSummary("List the Orvano skills built into this server: each skill's name, description and resource URI.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound);

        skills.MapGet("/{name}", Get)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents()
            .WithName("skill.get")
            .WithSummary("Read one Orvano skill as Markdown: when to use it, the SDK calls, common mistakes and a checklist.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, AiErrors.SkillNotFound)
            .McpTool("get_skill", GetTitle, GetTool);
    }

    private static Ok<SkillList> List(SkillCatalog catalog) =>
        TypedResults.Ok(new SkillList(McpServerSetup.Version, [.. catalog.Pack.Skills.Select(s => new SkillSummary(s.Name, s.Description, SkillNames.UriOf(s.Name)))]));

    private static Results<Ok<Skill>, ProblemResult> Get(
        [Description("The skill's name, such as orvano-quickstart or orvano-realtime.")]
        [FromRoute(Name = "name"), StringLength(SkillNames.MaxLength, MinimumLength = 1), RegularExpression(SkillNames.Pattern)] string name,
        SkillCatalog catalog)
    {
        var skill = catalog.Pack.Find(name);
        if (skill is null)
        {
            return AiErrors.SkillNotFound.Problem($"No skill is named {name}.");
        }

        return TypedResults.Ok(new Skill(skill.Name, skill.Description, SkillNames.UriOf(skill.Name), McpServerSetup.Version, skill.Markdown));
    }
}
