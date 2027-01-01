using Microsoft.AspNetCore.Http;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Permissions;
using Orvano.Wire;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.Sites;

/// <summary>
/// What an agent caller may do with a site (spec 0090, AC-15 and AC-19): it sees env names, never values, and it deploys
/// to a Next.js site, moves production on one, or moves it to a Next.js deployment, whose code runs with the project's
/// secrets, only with the <c>admin</c> scope, the rule a function deploy follows (spec 0060, 0062).
/// </summary>
internal static class SiteAgents
{
    /// <summary>Whether the caller is an agent, whose <see cref="Site"/> answers carry no env value.</summary>
    public static bool IsAgent(ITenantContext tenant)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return tenant.Actor.Type == ActorType.Agent;
    }

    /// <summary>
    /// The refusal of a change to what a Next.js site runs by an agent token without <c>admin</c>, or null when the
    /// caller may make it (a person, an admin scope agent, or a static site and deployment). A move asks twice, with the
    /// site's framework and with the kind of the deployment that would go live, both read from locked rows.
    /// </summary>
    public static ProblemResult? NextJsChangeRefused(ITenantContext tenant, HttpContext http, string frameworkOrKind, string change)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (frameworkOrKind != SiteFrameworks.NextJsName || !IsAgent(tenant) || http.CallerScopesOf()?.Contains(PermissionScopes.Admin) == true)
        {
            return null;
        }

        return AccessErrors.AgentApprovalRequired.Problem(
            $"{change} changes code that runs with the project's secrets, so this agent token needs the admin scope. A person, or an agent token holding admin, must make this change.");
    }

    /// <summary>The refusal of env values an agent sent (AC-19).</summary>
    public static ProblemResult EnvRefused() =>
        SitesErrors.EnvPeopleOnly.Problem("An agent token never sets a site's environment values; this request carried env_production or env_preview values.");
}
