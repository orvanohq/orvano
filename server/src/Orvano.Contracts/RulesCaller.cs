using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// The caller facts the permission engine needs (spec 0051), for a module that asks another module to decide under
/// rules: who the caller is, the user it acts as, that user's labels and whether it bypasses rules. Made from and turned
/// back into the permission engine's caller by <c>Orvano.Infrastructure</c>, never built by hand.
/// </summary>
/// <param name="Kind">The kind of caller.</param>
/// <param name="UserId">The user it acts as, for a user caller.</param>
/// <param name="Labels">The user's labels, read with the session.</param>
/// <param name="Bypass">Whether the caller bypasses rules (server keys, members, agents with <c>admin</c>).</param>
public sealed record RulesCaller(RulesCallerKind Kind, UserId? UserId, IReadOnlyList<string> Labels, bool Bypass);

/// <summary>The kinds of <see cref="RulesCaller"/>.</summary>
public enum RulesCallerKind
{
    /// <summary>A signed in app user, under rules.</summary>
    User,

    /// <summary>No credential, under rules.</summary>
    Guest,

    /// <summary>An agent token, under rules unless it holds <c>admin</c>.</summary>
    Agent,

    /// <summary>A server key, which bypasses rules.</summary>
    ApiKey,

    /// <summary>A project member (console account), which bypasses rules.</summary>
    Account,
}
