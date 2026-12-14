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

    /// <summary>
    /// The run and depth of the function key that made this request (spec 0064, AC-11), which the outbox writer stamps on every
    /// event it writes; null for every other caller, job and consumer.
    /// </summary>
    CallChain? CallChain => null;

    /// <summary>
    /// The MCP tool whose in process call made this request (spec 0080, AC-2), which the audit writer stores on an agent's
    /// row; null for every request that did not come through the MCP server, and for every job and consumer.
    /// </summary>
    string? McpTool => null;
}

/// <summary>The run and depth of a function key's call (spec 0064, AC-11). It never leaves the server.</summary>
/// <param name="RunId">The run the key was issued for.</param>
/// <param name="Depth">The key's depth, 1 to 10.</param>
public sealed record CallChain(Guid RunId, int Depth);
