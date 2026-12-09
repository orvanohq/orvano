using Orvano.Wire.Errors;

namespace Orvano.Wire.Mcp;

/// <summary>
/// The four <c>mcp.</c> codes (spec 0035, "API surface"). Two are tool errors that never travel as an HTTP status of a
/// <c>/v1</c> operation; two answer <c>/mcp</c> itself. They live here so the CLI's local MCP server (feature 78) answers
/// the same codes; the Ai module registers them.
/// </summary>
public static class McpErrors
{
    private const string Docs = "/docs/start/mcp/";

    /// <summary>A tool call whose arguments break the tool's input rules; nothing was sent.</summary>
    public static readonly ErrorDefinition ArgumentInvalid = new("mcp.argument_invalid", 400, "Tool arguments invalid",
        "The tool call has arguments the tool does not take, lacks a required one, or has one of the wrong type. Nothing was sent to the API.",
        "Read the tool's input schema in tools/list, fix the arguments named below and call the tool again.",
        Docs);

    /// <summary>A read tool's answer over <c>Ai:Mcp:MaxResultBytes</c>; the body is not returned.</summary>
    public static readonly ErrorDefinition ResultTooLarge = new("mcp.result_too_large", 413, "Tool result too large",
        "The answer of a read tool was larger than the server returns to an agent (Ai:Mcp:MaxResultBytes, 256 KiB by default), so it was dropped.",
        "Ask for less: use select, filter or a smaller limit.",
        Docs);

    /// <summary><c>/mcp</c> without an agent token.</summary>
    public static readonly ErrorDefinition AgentTokenRequired = new("mcp.agent_token_required", 401, "Agent token required",
        "The MCP endpoint takes only an agent token, sent as Authorization: Bearer ora_... API keys, CLI logins and user tokens are refused.",
        "Issue an agent token for the project in the console or with orvano agent-tokens create, and send it as a bearer token.",
        Docs);

    /// <summary><c>/mcp</c> from a browser origin that is neither the public URL's nor allow listed.</summary>
    public static readonly ErrorDefinition OriginForbidden = new("mcp.origin_forbidden", 403, "Origin not allowed",
        "The request came from a browser page whose origin is neither this server's public URL nor listed in Ai:Mcp:AllowedOrigins.",
        "Call the MCP endpoint from your editor or agent, not a web page, or ask the admin to add the origin to Ai:Mcp:AllowedOrigins.",
        Docs);

    /// <summary>Every <c>mcp.</c> code.</summary>
    public static IReadOnlyList<ErrorDefinition> All { get; } = [ArgumentInvalid, ResultTooLarge, AgentTokenRequired, OriginForbidden];
}
