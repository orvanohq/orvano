using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Api.Access;

/// <summary>
/// The organization roles, lowest first (spec 0011, "Role ladder"): each role may do everything the ones below it may.
/// An endpoint names the lowest role that may call it.
/// </summary>
public enum ApiRole
{
    /// <summary>Reads anything in the organization and its projects.</summary>
    Viewer = 0,

    /// <summary>Also creates and changes anything inside a project, and creates projects.</summary>
    Developer = 1,

    /// <summary>Also instance settings, members, invitations, deleting a project and the audit log.</summary>
    Admin = 2,
}

/// <summary>The wire names of <see cref="ApiRole"/>: <c>viewer</c>, <c>developer</c> and <c>admin</c>.</summary>
public static class ApiRoles
{
    /// <summary>The wire name of <see cref="ApiRole.Viewer"/>.</summary>
    public const string Viewer = "viewer";

    /// <summary>The wire name of <see cref="ApiRole.Developer"/>.</summary>
    public const string Developer = "developer";

    /// <summary>The wire name of <see cref="ApiRole.Admin"/>.</summary>
    public const string Admin = "admin";

    /// <summary>The role's wire name.</summary>
    public static string ToName(this ApiRole role) => role switch
    {
        ApiRole.Viewer => Viewer,
        ApiRole.Developer => Developer,
        ApiRole.Admin => Admin,
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown role."),
    };

    /// <summary>Parses a wire name exactly. Anything else is no role.</summary>
    public static bool TryParse(string? name, out ApiRole role)
    {
        (var found, role) = name switch
        {
            Viewer => (true, ApiRole.Viewer),
            Developer => (true, ApiRole.Developer),
            Admin => (true, ApiRole.Admin),
            _ => (false, ApiRole.Viewer),
        };
        return found;
    }
}

/// <summary>The access error codes. The Auth module, which answers them in its <c>Authorize</c> stage, registers them.</summary>
public static class AccessErrors
{
    /// <summary><c>auth.role_required</c>: the caller's role is below the endpoint's mark (spec 0011, AC-2).</summary>
    public static readonly ErrorDefinition RoleRequired = new("auth.role_required", 403, "Your role can't do this",
        "The caller is a member of the organization, but this call needs a higher role. The `detail` names the role it needs and the role the caller holds. Viewers never make changes.",
        "Ask an admin to change your role on the Members page.",
        "/docs/start/members-and-roles/");

    /// <summary><c>auth.csrf_failed</c>: a change made with a console session failed the CSRF or <c>Origin</c> check (spec 0010).</summary>
    public static readonly ErrorDefinition CsrfFailed = new("auth.csrf_failed", 403, "Request not from the console",
        "A change made with a console session must come from the console itself: it needs the `Orvano-Csrf` header from the session, and its `Origin` must be this server's own.",
        "Send the request from the console. Behind a proxy, check that Api:TrustedProxies lets Orvano see the real scheme and host.");

    /// <summary><c>auth.scope_required</c>: the key does not hold the endpoint's scope (spec 0013, AC-13).</summary>
    public static readonly ErrorDefinition ScopeRequired = new("auth.scope_required", 403, "This key lacks a scope",
        "The caller is a valid key of the project, but it does not hold the scope this call needs. The `detail` names the scope. `write` does not include `read`.",
        "Create a key that holds the scope named in detail. Scopes cannot be added to a key.",
        "/docs/start/api-keys/");

    /// <summary><c>agent_token.dry_run_only</c>: a dry run only agent token sent a change without <c>Orvano-Dry-Run: true</c> (spec 0033, AC-14).</summary>
    public static readonly ErrorDefinition AgentTokenDryRunOnly = new("agent_token.dry_run_only", 403, "This token may only dry run",
        "The agent token was issued as dry run only: every POST, PATCH and DELETE must carry `Orvano-Dry-Run: true` and is then answered with what it would do, changing nothing. Only revoking the token itself is a real change it may make.",
        "Resend the request with the header Orvano-Dry-Run: true, or ask the person who issued this token for one that may make changes.",
        "/docs/start/agent-tokens/");

    /// <summary><c>agent.approval_required</c>: an agent tried an admin only change its token cannot make (spec 0033; spec 0061 moved migrations to the approval queue).</summary>
    public static readonly ErrorDefinition AgentApprovalRequired = new("agent.approval_required", 403, "A person must approve this",
        "An agent token may not make this change: it is an admin only change (room rules, bucket rules or `public`, webhooks, email sends and topics, opening a function's invoke rule or changing the code it runs, giving a user a label) that the token's scopes do not cover. The `detail` names the reason. Nothing ran. A migration that drops data or changes rules no longer answers this: it waits for a person's approval instead (spec 0061).",
        "A person must make this change in the console, or give the agent a token with the admin scope where that is enough.",
        "/docs/start/agent-tokens/");

    /// <summary>The access errors of spec 0033, registered by the Ai module.</summary>
    public static IReadOnlyList<ErrorDefinition> AgentErrors { get; } = [AgentTokenDryRunOnly, AgentApprovalRequired];
}

/// <summary>The lowest role that may call the endpoint (spec 0011, AC-1).</summary>
/// <param name="Role">The role.</param>
public sealed record RequiresRoleMetadata(ApiRole Role);

/// <summary>Marks an endpoint only a person signed in to the console may call, whatever their role: their own account.</summary>
public sealed class RequiresSessionMetadata
{
    /// <summary>The one instance.</summary>
    public static readonly RequiresSessionMetadata Instance = new();

    private RequiresSessionMetadata()
    {
    }
}

/// <summary>
/// Marks a <see cref="RequiresSessionMetadata"/> endpoint a CLI login may call too (spec 0031): only reading and ending
/// the caller's own session. Every other <c>.RequiresSession()</c> endpoint refuses a CLI login.
/// </summary>
public sealed class AllowsCliLoginMetadata
{
    /// <summary>The one instance.</summary>
    public static readonly AllowsCliLoginMetadata Instance = new();

    private AllowsCliLoginMetadata()
    {
    }
}

/// <summary>
/// Marks a <c>management</c> endpoint a CLI login may never call, whatever its role (spec 0063): a consent that must be
/// given in the console in a browser. Not an access mark: it sits beside one, and <c>AccessCoverage</c> refuses it on
/// any other surface.
/// </summary>
public sealed class RefusesCliLoginMetadata
{
    /// <summary>The one instance.</summary>
    public static readonly RefusesCliLoginMetadata Instance = new();

    private RefusesCliLoginMetadata()
    {
    }
}

/// <summary>
/// The caller's role in the organization, set by the <c>Identify</c> stage from the membership read on this very
/// request. Absent when the caller holds no membership. Nothing caches it, so a role change applies on the next request.
/// </summary>
/// <param name="Role">The role.</param>
public sealed record CallerRole(ApiRole Role);

/// <summary>
/// The access marks (spec 0011, "Declaring roles"). Every <c>management</c> endpoint carries exactly one:
/// <c>.AllowAnonymous()</c>, <see cref="RequiresSession{TBuilder}"/> or <see cref="RequiresRole{TBuilder}"/>.
/// </summary>
public static class AccessConventions
{
    /// <summary>
    /// Only a caller holding <paramref name="role"/> or a higher one may call the endpoint. Declares
    /// <c>auth.role_required</c>, which the <c>Authorize</c> stage answers to a lower role.
    /// </summary>
    public static TBuilder RequiresRole<TBuilder>(this TBuilder builder, ApiRole role)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(new RequiresRoleMetadata(role), new Conventions.DeclaredErrorsMetadata([AccessErrors.RoleRequired]));
    }

    /// <summary>Only a person signed in to the console may call the endpoint, whatever their role.</summary>
    public static TBuilder RequiresSession<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(RequiresSessionMetadata.Instance);
    }

    /// <summary>A <c>.RequiresSession()</c> endpoint a CLI login may call too (spec 0031).</summary>
    public static TBuilder AllowsCliLogin<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(AllowsCliLoginMetadata.Instance);
    }

    /// <summary>
    /// A CLI login may not call the endpoint even when its role allows it (spec 0063): the <c>Authorize</c> stage answers
    /// <c>403</c> <c>auth.forbidden</c>. Goes beside the endpoint's access mark, on <c>management</c> endpoints only.
    /// </summary>
    public static TBuilder RefusesCliLogin<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(RefusesCliLoginMetadata.Instance);
    }

    /// <summary>
    /// The access marks on an endpoint, by kind: <c>anonymous</c>, <c>session</c> and <c>role:&lt;name&gt;</c> once per
    /// distinct role. A correctly marked <c>management</c> endpoint has exactly one entry.
    /// </summary>
    public static IReadOnlyList<string> MarksOf(IReadOnlyList<object> metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var marks = new List<string>();
        if (metadata.OfType<Microsoft.AspNetCore.Authorization.IAllowAnonymous>().Any())
        {
            marks.Add("anonymous");
        }

        if (metadata.OfType<RequiresSessionMetadata>().Any())
        {
            marks.Add("session");
        }

        marks.AddRange(metadata.OfType<RequiresRoleMetadata>().Select(m => "role:" + m.Role.ToName()).Distinct(StringComparer.Ordinal));
        return marks;
    }

    /// <summary>The caller's role on this request, or <see langword="null"/> when they hold no membership.</summary>
    public static ApiRole? CallerRoleOf(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Features.Get<CallerRole>()?.Role;
    }
}
