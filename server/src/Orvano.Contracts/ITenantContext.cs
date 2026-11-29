using System.Net;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Who is calling, and for which organization and project. Set once per request or job scope. Every outbox event and
/// audit row reads its actor from here (spec 0005, "Tenant context").
/// </summary>
public interface ITenantContext
{
    /// <summary>The organization the call acts in, when known.</summary>
    OrganizationId? OrganizationId { get; }

    /// <summary>The project the call acts in, when known. EF Core transactions apply it as the project wall setting.</summary>
    ProjectId? ProjectId { get; }

    /// <summary>The caller. Reading it before it is set throws, so a missing sign in check fails loudly.</summary>
    Actor Actor { get; }

    /// <summary>The caller's IP address, when known.</summary>
    IPAddress? ClientIp { get; }

    /// <summary>The request ID, when known.</summary>
    RequestId? RequestId { get; }
}
