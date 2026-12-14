namespace Orvano.Wire.Mcp;

/// <summary>How an editor reaches this Orvano's MCP server (spec 0080, AC-6). It holds no token, key or secret.</summary>
/// <param name="Enabled">Whether <c>/mcp</c> answers (<c>Ai:Mcp:Enabled</c>).</param>
/// <param name="OauthEnabled">Whether an editor can sign in with the browser (spec 0063); always false when <c>Enabled</c> is false.</param>
/// <param name="ServerUrl">The instance's public origin, with no trailing slash: what <c>orvano login</c> and <c>orvano mcp</c> take.</param>
/// <param name="Url">The MCP endpoint: <c>ServerUrl</c> plus <c>/mcp</c>.</param>
public sealed record McpSetup(bool Enabled, bool OauthEnabled, string ServerUrl, string Url);
