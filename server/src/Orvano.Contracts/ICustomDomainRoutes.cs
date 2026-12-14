using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// The custom domain host set (spec 0083, AC-8): every domain's host with its project and target, kept in memory by the
/// Sites module and read again every few seconds. The Functions module's <c>function_domains</c> branch asks it which
/// function an active function domain calls; the lookup is a memory read, safe in a host branch matcher.
/// </summary>
public interface ICustomDomainRoutes
{
    /// <summary>The route of a request's <c>Host</c> header (port and a trailing dot dropped, no case, ASCII only), or null.</summary>
    /// <param name="hostHeader">The request's <c>Host</c> header as sent.</param>
    CustomDomainRoute? Find(string? hostHeader);
}

/// <summary>One custom domain in the host set.</summary>
/// <param name="DomainId">The domain.</param>
/// <param name="ProjectId">The project that holds it.</param>
/// <param name="Verified">Whether it is verified; only a verified domain with a target routes.</param>
/// <param name="SiteName">The site it routes to, or null.</param>
/// <param name="DeploymentId">The pinned deployment of that site, or null for its production deployment.</param>
/// <param name="FunctionId">The function it routes to, or null.</param>
public sealed record CustomDomainRoute(DomainId DomainId, ProjectId ProjectId, bool Verified, string? SiteName, SiteDeploymentId? DeploymentId,
    FunctionId? FunctionId)
{
    /// <summary>Whether the domain routes now: verified and attached to a site or a function.</summary>
    public bool Active => Verified && (SiteName is not null || FunctionId is not null);

    /// <summary>Whether the domain is an active function domain, which the Functions module's branch answers.</summary>
    public bool IsActiveFunction => Verified && FunctionId is not null;
}
