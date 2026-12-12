using Microsoft.AspNetCore.Http;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Permissions;
using Orvano.Wire;
using Orvano.Wire.Errors;

namespace Orvano.Modules.Functions.Functions;

/// <summary>
/// A function's <c>invoke</c> rule (spec 0062, AC-1): 0 to 50 principals of spec 0030's language, limited to
/// <c>any</c>, <c>guests</c>, <c>users</c>, <c>user:&lt;id&gt;</c> and <c>label:&lt;label&gt;</c>, stored without
/// repeats in <see cref="Principal"/> order. Empty lets only bypass callers call.
/// </summary>
internal static class InvokeRules
{
    /// <summary>The list as stored, or null with a field error for each principal that breaks the rule.</summary>
    public static string[]? Parse(IReadOnlyList<string?>? list, List<FieldError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (list is null)
        {
            errors.Add(new FieldError("body", "invoke", "invalid_value", "invoke is a list of principals; send [] to close the function."));
            return null;
        }

        if (list.Count > Principal.MaxPerList)
        {
            errors.Add(new FieldError("body", "invoke", "too_many", $"invoke holds at most {Principal.MaxPerList} principals."));
            return null;
        }

        var principals = new SortedSet<Principal>();
        var before = errors.Count;
        for (var i = 0; i < list.Count; i++)
        {
            if (!Principal.TryParse(list[i], out var principal, out var error))
            {
                errors.Add(new FieldError("body", $"invoke[{i}]", "invalid_value", error));
                continue;
            }

            if (principal.Kind == PrincipalKind.Owner)
            {
                errors.Add(new FieldError("body", $"invoke[{i}]", "invalid_value", "owner has no meaning for a call. Use any, guests, users, user:<user id> or label:<label>."));
                continue;
            }

            principals.Add(principal);
        }

        return errors.Count > before ? null : [.. principals.Select(p => p.ToString())];
    }

    /// <summary>Whether a caller under rules may call: one of the stored principals matches it.</summary>
    public static bool Allows(IReadOnlyList<string> rules, PermissionCaller caller)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(caller);
        foreach (var text in rules)
        {
            if (Principal.TryParse(text, out var principal, out _) && principal.Kind != PrincipalKind.Owner && principal.Matches(caller, null))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether <paramref name="after"/> names a principal <paramref name="before"/> lacks: a change that opens the function to more callers.</summary>
    public static bool Opens(IReadOnlyList<string> before, IReadOnlyList<string> after) => after.Any(p => !before.Contains(p, StringComparer.Ordinal));

    /// <summary>An agent token without <c>admin</c>: on these member endpoints, the one caller that may not open a function or change what runs.</summary>
    public static bool IsAgentUnderRules(ITenantContext tenant, HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(http);
        return tenant.Actor.Type == ActorType.Agent && http.CallerScopesOf()?.Contains(PermissionScopes.Admin) != true;
    }

    /// <summary>The refusal of <see cref="IsAgentUnderRules"/> (spec 0062, AC-1).</summary>
    public static ProblemResult AdminRequired(string change) =>
        AccessErrors.AgentApprovalRequired.Problem(
            $"{change}, and a running function holds a key that passes table rules, so this agent token needs the admin scope. A person, or an agent token holding admin, must make this change.");
}
