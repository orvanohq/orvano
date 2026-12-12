using Orvano.Wire.Ids;

namespace Orvano.Wire.Events;

// The approval events of spec 0061 ("Events"). No payload holds the preview lines, the reason, the note or the digest.

/// <summary>The payload of the <c>approval.requested</c> event.</summary>
/// <param name="ApprovalId">The new approval.</param>
/// <param name="Kind">What waits: <c>migration</c>.</param>
/// <param name="TargetId">The prefixed ID of what waits, such as <c>mig_…</c>.</param>
/// <param name="AgentTokenId">The agent token that asked.</param>
/// <param name="Title">The server built title, such as "Drop column legacy_slug from recipes".</param>
/// <param name="ExpiresAt">Until when a person can approve it.</param>
public sealed record ApprovalRequested(ApprovalId ApprovalId, string Kind, string TargetId, AgentTokenId AgentTokenId, string Title, DateTimeOffset ExpiresAt)
{
    /// <summary>The event type and audit action: <c>approval.requested</c>.</summary>
    public const string EventType = "approval.requested";

    /// <summary>The event's definition, registered by the Ai module.</summary>
    public static EventDefinition<ApprovalRequested> Definition { get; } = new(
        EventType,
        "An agent asked a person to approve a change",
        "Sent when an agent's change that drops data or changes permission rules waits for a person instead of running.",
        OrvanoJsonContext.Default.ApprovalRequested);
}

/// <summary>The payload of the <c>approval.approved</c> and <c>approval.rejected</c> events.</summary>
/// <param name="ApprovalId">The approval.</param>
/// <param name="Kind">What waited: <c>migration</c>.</param>
/// <param name="TargetId">The prefixed ID of what waited.</param>
/// <param name="AgentTokenId">The agent token that asked.</param>
public sealed record ApprovalDecided(ApprovalId ApprovalId, string Kind, string TargetId, AgentTokenId AgentTokenId)
{
    /// <summary>The event type and audit action of an approval that ran: <c>approval.approved</c>.</summary>
    public const string ApprovedType = "approval.approved";

    /// <summary>The event type and audit action of a rejection: <c>approval.rejected</c>.</summary>
    public const string RejectedType = "approval.rejected";

    /// <summary>The definition of <c>approval.approved</c>, registered by the Ai module.</summary>
    public static EventDefinition<ApprovalDecided> Approved { get; } = new(
        ApprovedType,
        "A person approved an agent's change",
        "Sent when a developer or admin approves an agent's change and it ran, once, as that person.",
        OrvanoJsonContext.Default.ApprovalDecided);

    /// <summary>The definition of <c>approval.rejected</c>, registered by the Ai module.</summary>
    public static EventDefinition<ApprovalDecided> Rejected { get; } = new(
        RejectedType,
        "A person rejected an agent's change",
        "Sent when a developer or admin rejects an agent's change. Nothing ran.",
        OrvanoJsonContext.Default.ApprovalDecided);
}

/// <summary>The payload of the <c>approval.voided</c> event.</summary>
/// <param name="ApprovalId">The approval.</param>
/// <param name="Kind">What waited: <c>migration</c>.</param>
/// <param name="TargetId">The prefixed ID of what waited.</param>
/// <param name="AgentTokenId">The agent token that asked.</param>
/// <param name="Reason">
/// Why it can no longer run: <c>plan_missing</c>, <c>plan_applied</c>, <c>plan_expired</c>, <c>plan_stale</c>,
/// <c>plan_invalid</c>, <c>plan_changed</c>, <c>agent_revoked</c>, <c>agent_expired</c>, <c>issuer_inactive</c>,
/// <c>issuer_role</c> or <c>scope_missing</c>.
/// </param>
public sealed record ApprovalVoided(ApprovalId ApprovalId, string Kind, string TargetId, AgentTokenId AgentTokenId, string Reason)
{
    /// <summary>The event type and audit action: <c>approval.voided</c>.</summary>
    public const string EventType = "approval.voided";

    /// <summary>The event's definition, registered by the Ai module.</summary>
    public static EventDefinition<ApprovalVoided> Definition { get; } = new(
        EventType,
        "An agent's change can no longer run",
        "Sent when a pending approval is voided because its plan changed, went stale or was applied, or the agent lost its token, its issuer or its scope. Nothing ran.",
        OrvanoJsonContext.Default.ApprovalVoided);
}
