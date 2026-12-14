using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The custom domain events of spec 0083 (AC-17). No payload holds the verification token, a DNS record or a resolver's answer.

/// <summary>The payload of every <c>domain.*</c> event: the domain after the change (before it, for <c>domain.deleted</c>).</summary>
/// <param name="DomainId">The domain.</param>
/// <param name="Domain">Its name in ASCII form, such as <c>shop.example.com</c>.</param>
/// <param name="Status"><c>pending</c> or <c>verified</c>.</param>
/// <param name="SiteId">The site it routes to, or null.</param>
/// <param name="DeploymentId">The site deployment it is pinned to, or null for the site's production deployment.</param>
/// <param name="FunctionId">The function it routes to, or null.</param>
/// <param name="Reason">For <c>domain.unverified</c>: <c>record_missing</c> or <c>claimed_elsewhere</c>; otherwise null.</param>
public sealed record DomainChanged(DomainId DomainId, string Domain, string Status, SiteId? SiteId, SiteDeploymentId? DeploymentId, FunctionId? FunctionId,
    string? Reason)
{
    /// <summary>The type of a new domain.</summary>
    public const string CreatedType = "domain.created";

    /// <summary>The type of a target change.</summary>
    public const string UpdatedType = "domain.updated";

    /// <summary>The type of a passing ownership check.</summary>
    public const string VerifiedType = "domain.verified";

    /// <summary>The type of a lost ownership.</summary>
    public const string UnverifiedType = "domain.unverified";

    /// <summary>The type of a removed domain.</summary>
    public const string DeletedType = "domain.deleted";

    /// <summary><c>domain.created</c>, registered by the Sites module.</summary>
    public static EventDefinition<DomainChanged> Created { get; } = new(
        CreatedType,
        "A custom domain was added",
        "Sent when a developer adds a custom domain to a project. It is pending until its TXT record is checked; it routes nothing yet.",
        OrvanoJsonContext.Default.DomainChanged);

    /// <summary><c>domain.updated</c>, registered by the Sites module.</summary>
    public static EventDefinition<DomainChanged> Updated { get; } = new(
        UpdatedType,
        "A custom domain's target changed",
        "Sent when a domain is attached to a site, a pinned deployment or a function, or detached, including when its site or function is deleted.",
        OrvanoJsonContext.Default.DomainChanged);

    /// <summary><c>domain.verified</c>, registered by the Sites module.</summary>
    public static EventDefinition<DomainChanged> Verified { get; } = new(
        VerifiedType,
        "A custom domain was verified",
        "Sent when Orvano finds the domain's TXT record and the project now holds the name. With a target, the domain routes and takes a certificate.",
        OrvanoJsonContext.Default.DomainChanged);

    /// <summary><c>domain.unverified</c>, registered by the Sites module.</summary>
    public static EventDefinition<DomainChanged> Unverified { get; } = new(
        UnverifiedType,
        "A custom domain lost its verification",
        "Sent when a verified domain goes back to pending: its TXT record was missing for longer than the grace (record_missing), or another project proved the name while the record was gone (claimed_elsewhere). It stops routing.",
        OrvanoJsonContext.Default.DomainChanged);

    /// <summary><c>domain.deleted</c>, registered by the Sites module.</summary>
    public static EventDefinition<DomainChanged> Deleted { get; } = new(
        DeletedType,
        "A custom domain was removed",
        "Sent when a domain is removed from a project. The name stops routing at once and is free for any project.",
        OrvanoJsonContext.Default.DomainChanged);
}
