using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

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
    /// <summary>Only a caller holding <paramref name="role"/> or a higher one may call the endpoint.</summary>
    public static TBuilder RequiresRole<TBuilder>(this TBuilder builder, ApiRole role)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(new RequiresRoleMetadata(role));
    }

    /// <summary>Only a person signed in to the console may call the endpoint, whatever their role.</summary>
    public static TBuilder RequiresSession<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithMetadata(RequiresSessionMetadata.Instance);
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
