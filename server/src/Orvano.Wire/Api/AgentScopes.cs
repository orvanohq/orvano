namespace Orvano.Wire.Api;

/// <summary>
/// The scopes an agent token may hold (spec 0033, "Tokens and formats"): the seventeen <see cref="ApiScopes"/> that do
/// work, in their list order, then <c>admin</c>. <c>auth.forward_client_ip</c> is not among them: an agent never
/// forwards an end user's address. <c>admin</c> grants no endpoint; it only lets the agent's tenant SQL skip the
/// project's permission rules (spec 0030).
/// </summary>
public static class AgentScopes
{
    /// <summary>Skips every table permission rule: the agent's tenant SQL runs under bypass.</summary>
    public const string Admin = "admin";

    /// <summary>Every agent scope, in the order a token stores its scopes in.</summary>
    public static IReadOnlyList<string> All { get; } =
        [.. ApiScopes.All.Where(s => s != ApiScopes.AuthForwardClientIp), Admin];

    /// <summary>Whether <paramref name="scope"/> is one of <see cref="All"/>, compared exactly.</summary>
    public static bool IsKnown(string? scope) => scope is not null && All.Contains(scope, StringComparer.Ordinal);
}
