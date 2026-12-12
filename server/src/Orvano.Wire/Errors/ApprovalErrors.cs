namespace Orvano.Wire.Errors;

/// <summary>
/// The approval queue's error codes (spec 0061, "Errors"). They live in Wire because the module that asks for an
/// approval (the Database module's <c>migration.apply</c>) answers <see cref="LimitReached"/> too; the Ai module
/// registers them all.
/// </summary>
public static class ApprovalErrors
{
    private const string Docs = "/docs/start/approvals/";

    /// <summary><c>approval.not_found</c> (404).</summary>
    public static readonly ErrorDefinition NotFound = new("approval.not_found", 404, "Approval not found",
        "The project has no approval with this ID, or the caller may not see it: an agent sees only the approvals its own token asked for. The trim deletes approvals 90 days after they end.",
        "List the project's approvals. An ID starts with apr_.",
        Docs);

    /// <summary><c>approval.decided</c> (409).</summary>
    public static readonly ErrorDefinition Decided = new("approval.decided", 409, "Approval already decided",
        "The approval is no longer pending: someone approved or rejected it, or it was voided because it could no longer run. The detail names its status.",
        "Refresh the list: someone approved, rejected or voided it.",
        Docs);

    /// <summary><c>approval.expired</c> (409).</summary>
    public static readonly ErrorDefinition Expired = new("approval.expired", 409, "Approval expired",
        "The approval passed its expiry: the plan or the agent's token it was asked with expired. Nothing changed.",
        "The plan or the agent's token expired. The agent can plan and ask again.",
        Docs);

    /// <summary><c>approval.stale</c> (409).</summary>
    public static readonly ErrorDefinition Stale = new("approval.stale", 409, "This approval can no longer run",
        "The plan changed, was applied, discarded or went stale, or the agent lost its token, its issuer or its scope since the request. Nothing ran, and the approval is now voided; the detail names the reason.",
        "The plan changed or the agent lost its rights since the request, so it was voided. The agent can plan and ask again.",
        Docs);

    /// <summary><c>approval.in_progress</c> (409, with <c>Retry-After</c>).</summary>
    public static readonly ErrorDefinition InProgress = new("approval.in_progress", 409, "Approval being decided",
        "Another request is deciding this approval right now (an approve may run its change for up to the apply timeout). Nothing changed.",
        "Someone is deciding it right now. Wait a few seconds and refresh.",
        Docs);

    /// <summary><c>approval.limit_reached</c> (409).</summary>
    public static readonly ErrorDefinition LimitReached = new("approval.limit_reached", 409, "Too many pending approvals",
        "The project already holds the most pending approvals this instance allows (Ai:Approvals:MaxPendingPerProject). Decided and expired ones do not count.",
        "Approve or reject the pending ones first. A project holds at most 100 pending approvals unless the instance allows more.",
        Docs);

    /// <summary>Every approval code.</summary>
    public static IReadOnlyList<ErrorDefinition> All { get; } = [NotFound, Decided, Expired, Stale, InProgress, LimitReached];
}
