using Orvano.Infrastructure.Api.Access;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Ai;

/// <summary>The Ai module's own error codes (spec 0033, "Errors"). The agent credential and access codes live in Infrastructure.</summary>
internal static class AiErrors
{
    private const string Docs = "/docs/start/agent-tokens/";

    public static readonly ErrorDefinition AgentTokenNotFound = new("agent_token.not_found", 404, "Agent token not found",
        "The project has no agent token with this ID. It may belong to another project, or the trim deleted it 30 days after it ended.",
        "List the project's agent tokens. An ID starts with agt_, never ora_.",
        Docs);

    public static readonly ErrorDefinition AgentTokenLimitReached = new("agent_token.limit_reached", 409, "Too many agent tokens",
        "The project already holds the most live agent tokens this instance allows (Ai:AgentTokens:MaxLivePerProject). Revoked and expired tokens do not count.",
        "Revoke tokens you no longer use. A project holds at most 100 live agent tokens unless the instance allows more.",
        Docs);

    // Spec 0069: a slug of the right shape that no docs page has.
    public static readonly ErrorDefinition DocsPageNotFound = new("docs.page_not_found", 404, "Docs page not found",
        "No docs page built into this server has this slug. Slugs follow the docs site's paths, such as start/mcp.",
        "Call search_docs (GET /v1/docs/search) to find the page.",
        "/docs/start/mcp-resources-prompts/");

    // Spec 0078: a skill name of the right shape that the pack lacks.
    public static readonly ErrorDefinition SkillNotFound = new("skills.skill_not_found", 404, "Skill not found",
        "No Orvano skill built into this server has this name. Names start with orvano-, such as orvano-quickstart.",
        "Call skill.list (GET /v1/skills) for the skill names.",
        "/docs/start/skills/");

    /// <summary>
    /// Every code the module registers: its own, the agent refusals, the agent access codes, the MCP codes (spec 0035)
    /// and the approval codes (spec 0061).
    /// </summary>
    public static IReadOnlyList<ErrorDefinition> All { get; } =
        [AgentTokenNotFound, AgentTokenLimitReached, DocsPageNotFound, SkillNotFound, .. CredentialErrors.AgentRefusals, .. AccessErrors.AgentErrors, .. Orvano.Wire.Mcp.McpErrors.All, .. ApprovalErrors.All, .. OAuth.OAuthErrors.All];
}
