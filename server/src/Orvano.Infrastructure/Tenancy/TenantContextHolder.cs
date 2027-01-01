using System.Net;
using System.Text.RegularExpressions;
using Orvano.Contracts;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Tenancy;

/// <summary>
/// The scoped <see cref="ITenantContext"/>. Set once per scope by whatever starts the work (a request middleware in later
/// features, a job, a test); a second set throws, and reading <see cref="Actor"/> before it is set throws.
/// </summary>
public sealed partial class TenantContextHolder : ITenantContext
{
    private Actor? _actor;
    private int _set;
    private int _requestSet;
    private int _projectSet;
    private int _forwarded;
    private int _chainSet;
    private int _mcpToolSet;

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

    /// <inheritdoc />
    public CallChain? CallChain { get; private set; }

    /// <inheritdoc />
    public string? McpTool { get; private set; }

    /// <summary>Whether the caller has been set in this scope.</summary>
    public bool IsSet => Volatile.Read(ref _set) == 1;

    /// <summary>Whether <see cref="SetRequest"/> ran in this scope.</summary>
    public bool IsRequestSet => Volatile.Read(ref _requestSet) == 1;

    /// <summary>
    /// Sets the request ID and client IP, once, at the start of a request (spec 0006, stage 2). The caller is set later
    /// with <see cref="Set"/>. A second call throws.
    /// </summary>
    public void SetRequest(RequestId requestId, IPAddress? clientIp)
    {
        if (Interlocked.Exchange(ref _requestSet, 1) == 1)
        {
            throw new InvalidOperationException("The request ID and client IP are already set for this scope.");
        }

        RequestId = requestId;
        ClientIp = clientIp;
    }

    /// <summary>
    /// Replaces the client IP with the end user's address a forwarding key vouched for (spec 0026), once per request,
    /// whether or not a caller is set yet. Throws before <see cref="SetRequest"/> and on a second call.
    /// </summary>
    public void ForwardClientIp(IPAddress clientIp)
    {
        ArgumentNullException.ThrowIfNull(clientIp);
        if (!IsRequestSet)
        {
            throw new InvalidOperationException("Set the request before forwarding its client IP.");
        }

        if (Interlocked.Exchange(ref _forwarded, 1) == 1)
        {
            throw new InvalidOperationException("The client IP was already forwarded in this scope.");
        }

        ClientIp = clientIp;
    }

    /// <summary>
    /// Sets the caller. Throws when it was already set in this scope, or when it is given a client IP or request ID
    /// after <see cref="SetRequest"/> ran (a request's values come from the request only).
    /// </summary>
    public void Set(Actor actor, OrganizationId? organizationId = null, ProjectId? projectId = null, IPAddress? clientIp = null, RequestId? requestId = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (IsRequestSet && (clientIp is not null || requestId is not null))
        {
            throw new InvalidOperationException("The request ID and client IP come from the request; do not pass them after SetRequest.");
        }

        if (Interlocked.Exchange(ref _set, 1) == 1)
        {
            throw new InvalidOperationException("The tenant context is already set for this scope.");
        }

        _actor = actor;
        OrganizationId = organizationId;
        ProjectId = projectId;
        if (!IsRequestSet)
        {
            ClientIp = clientIp;
            RequestId = requestId;
        }
    }

    /// <summary>
    /// Sets the project the caller acts in (spec 0012), once, after <see cref="Set"/>. The organization never changes.
    /// Throws when no caller is set yet, or when a project was already set in this scope.
    /// </summary>
    public void SetProject(ProjectId projectId)
    {
        if (!IsSet)
        {
            throw new InvalidOperationException("Set the caller before the project.");
        }

        if (ProjectId is not null || Interlocked.Exchange(ref _projectSet, 1) == 1)
        {
            throw new InvalidOperationException("The project is already set for this scope.");
        }

        ProjectId = projectId;
    }

    /// <summary>
    /// Sets the call chain of a function key (spec 0064, AC-11), once, after <see cref="Set"/> with a function actor. Only the function
    /// key identify stage calls it. Throws otherwise.
    /// </summary>
    public void SetCallChain(CallChain chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        if (!IsSet || Actor.Type != ActorType.Function)
        {
            throw new InvalidOperationException("Only a function key's caller carries a call chain; set the function actor first.");
        }

        if (chain.Depth is < 1 or > 10)
        {
            throw new ArgumentOutOfRangeException(nameof(chain), chain.Depth, "A call chain's depth is 1 to 10.");
        }

        if (Interlocked.Exchange(ref _chainSet, 1) == 1)
        {
            throw new InvalidOperationException("The call chain is already set for this scope.");
        }

        CallChain = chain;
    }

    /// <summary>
    /// Sets the MCP tool of an in process request (spec 0080, AC-2), once, from <c>McpToolCallFeature</c>. Only stage 2
    /// calls it; nothing a client sends reaches it. Throws on an empty name and on a second call.
    /// </summary>
    public void SetMcpTool(string tool)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        if (!McpToolPattern().IsMatch(tool))
        {
            throw new ArgumentException("An MCP tool mark is 1 to 100 characters of a to z, 0 to 9, '_', ':', '.' or '-', starting with a letter.", nameof(tool));
        }

        if (Interlocked.Exchange(ref _mcpToolSet, 1) == 1)
        {
            throw new InvalidOperationException("The MCP tool is already set for this scope.");
        }

        McpTool = tool;
    }

    [GeneratedRegex("^[a-z][a-z0-9_:.-]{0,99}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex McpToolPattern();
}
