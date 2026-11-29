using System.Net;
using Orvano.Contracts;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Tenancy;

/// <summary>
/// The scoped <see cref="ITenantContext"/>. Set once per scope by whatever starts the work (a request middleware in later
/// features, a job, a test); a second set throws, and reading <see cref="Actor"/> before it is set throws.
/// </summary>
public sealed class TenantContextHolder : ITenantContext
{
    private Actor? _actor;
    private int _set;

    /// <inheritdoc />
    public OrganizationId? OrganizationId { get; private set; }

    /// <inheritdoc />
    public ProjectId? ProjectId { get; private set; }

    /// <inheritdoc />
    public Actor Actor => _actor ?? throw new InvalidOperationException(
        "The tenant context has no actor. Set it once at the start of the scope (a background job uses Actor.System).");

    /// <inheritdoc />
    public IPAddress? ClientIp { get; private set; }

    /// <inheritdoc />
    public RequestId? RequestId { get; private set; }

    /// <summary>Whether the context has been set in this scope.</summary>
    public bool IsSet => Volatile.Read(ref _set) == 1;

    /// <summary>Sets the context. Throws when it was already set in this scope.</summary>
    public void Set(Actor actor, OrganizationId? organizationId = null, ProjectId? projectId = null, IPAddress? clientIp = null, RequestId? requestId = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (Interlocked.Exchange(ref _set, 1) == 1)
        {
            throw new InvalidOperationException("The tenant context is already set for this scope.");
        }

        _actor = actor;
        OrganizationId = organizationId;
        ProjectId = projectId;
        ClientIp = clientIp;
        RequestId = requestId;
    }
}
