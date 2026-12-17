using Orvano.Wire.Errors;

namespace Orvano.Modules.Ai.OAuth;

/// <summary>
/// The problem codes of the three <c>/v1/agent_authorization</c> operations (spec 0063, "Errors"). The routes outside
/// <c>/v1</c> answer OAuth JSON errors instead (<see cref="OAuthJson"/>).
/// </summary>
internal static class OAuthErrors
{
    private const string Docs = "/docs/start/mcp-oauth/";

    public static readonly ErrorDefinition NotFound = new("agent_authorization.not_found", 404, "Sign in request not found",
        "There is no sign in request waiting in this browser: it expired, was already answered, or was started in another browser.",
        "The request expired or was already answered. Start the sign in again from your MCP client.",
        Docs);

    public static readonly ErrorDefinition Decided = new("agent_authorization.decided", 409, "Sign in request already answered",
        "The sign in request was approved or denied already.",
        "This request was approved or denied already, perhaps by an answer that was lost on the way back. Start the sign in again from your MCP client.",
        Docs);

    // Spec 0097, SR-02.
    public static readonly ErrorDefinition Changed = new("agent_authorization.changed", 409, "Sign in request changed",
        "The sign in request waiting in this browser is not the one the page showed: another sign in started in this browser since.",
        "Nothing was approved. Reload the page, check which app is asking, and answer again.",
        Docs);

    public static IReadOnlyList<ErrorDefinition> All { get; } = [NotFound, Decided, Changed];
}
