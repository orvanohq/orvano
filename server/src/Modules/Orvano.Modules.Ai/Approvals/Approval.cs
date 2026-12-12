using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.Approvals;

/// <summary>The stored statuses of an approval (spec 0061, "Data model"); <c>expired</c> is never stored.</summary>
internal static class ApprovalStatuses
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Voided = "voided";
    public const string Expired = "expired";

    public static IReadOnlyList<string> Stored { get; } = [Pending, Approved, Rejected, Voided];
}

/// <summary>The kinds of target an approval can hold; a new kind (feature 76) is added here and in the table's check.</summary>
internal static class ApprovalKinds
{
    public const string Migration = "migration";

    public static IReadOnlyList<string> All { get; } = [Migration];
}

/// <summary>
/// An agent's request that a person approve a change (spec 0061). Created pending; one decision moves it to approved,
/// rejected or voided, and nothing moves it again. A pending one past <see cref="ExpiresAt"/> reads as expired.
/// </summary>
internal sealed class Approval
{
    private Approval(
        ApprovalId id, ProjectId projectId, OrganizationId organizationId, string kind, Guid targetId, string targetDisplayId, AgentTokenId agentTokenId,
        string agentName, AccountId issuedBy, string via, string title, string? reason, string previewJson, byte[] digest,
        DateTimeOffset expiresAt, DateTimeOffset createdAt)
    {
        Id = id;
        ProjectId = projectId;
        OrganizationId = organizationId;
        Kind = kind;
        TargetId = targetId;
        TargetDisplayId = targetDisplayId;
        AgentTokenId = agentTokenId;
        AgentName = agentName;
        IssuedBy = issuedBy;
        Via = via;
        Title = title;
        Reason = reason;
        Preview = previewJson;
        Digest = digest;
        Status = ApprovalStatuses.Pending;
        ExpiresAt = expiresAt;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    // For EF Core.
    private Approval()
    {
        Kind = TargetDisplayId = AgentName = Via = Title = Preview = Status = string.Empty;
        Digest = [];
    }

    public ApprovalId Id { get; private set; }

    public ProjectId ProjectId { get; private set; }

    public OrganizationId OrganizationId { get; private set; }

    public string Kind { get; private set; }

    public Guid TargetId { get; private set; }

    /// <summary>The target's prefixed ID, such as <c>mig_…</c>.</summary>
    public string TargetDisplayId { get; private set; }

    public AgentTokenId AgentTokenId { get; private set; }

    public string AgentName { get; private set; }

    public AccountId IssuedBy { get; private set; }

    public string Via { get; private set; }

    public string Title { get; private set; }

    public string? Reason { get; private set; }

    /// <summary>The display snapshot as JSON (<c>jsonb</c>): shown, never run.</summary>
    public string Preview { get; private set; }

    public byte[] Digest { get; private set; }

    public string Status { get; private set; }

    public string? VoidReason { get; private set; }

    public string? Note { get; private set; }

    public AccountId? DecidedBy { get; private set; }

    public DateTimeOffset? DecidedAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>A new pending approval. The caller has checked the reason, title and digest.</summary>
    public static Approval Request(
        ProjectId projectId, OrganizationId organizationId, string kind, Guid targetId, string targetDisplayId, AgentTokenId agentTokenId,
        string agentName, AccountId issuedBy, string via, string title, string? reason, string previewJson, byte[] digest,
        DateTimeOffset expiresAt, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(digest);
        if (digest.Length != 32)
        {
            throw new ArgumentException("A digest is 32 bytes.", nameof(digest));
        }

        if (!ApprovalKinds.All.Contains(kind))
        {
            throw new ArgumentException($"Unknown approval kind '{kind}'.", nameof(kind));
        }

        return new Approval(ApprovalId.New(), projectId, organizationId, kind, targetId, targetDisplayId, agentTokenId, agentName, issuedBy, via,
            title, reason, previewJson, digest, expiresAt, now);
    }

    /// <summary>An approval read back with raw SQL, as stored.</summary>
    public static Approval Load(
        ApprovalId id, ProjectId projectId, OrganizationId organizationId, string kind, Guid targetId, string targetDisplayId, AgentTokenId agentTokenId,
        string agentName, AccountId issuedBy, string via, string title, string? reason, string previewJson, byte[] digest, string status, string? voidReason,
        string? note, AccountId? decidedBy, DateTimeOffset? decidedAt, DateTimeOffset expiresAt, DateTimeOffset createdAt, DateTimeOffset updatedAt) =>
        new(id, projectId, organizationId, kind, targetId, targetDisplayId, agentTokenId, agentName, issuedBy, via, title, reason, previewJson, digest, expiresAt, createdAt)
        {
            Status = status,
            VoidReason = voidReason,
            Note = note,
            DecidedBy = decidedBy,
            DecidedAt = decidedAt,
            UpdatedAt = updatedAt,
        };

    /// <summary>The status a reader sees: <c>expired</c> for a pending one past its expiry.</summary>
    public string StatusAt(DateTimeOffset now) => IsPending && ExpiresAt <= now ? ApprovalStatuses.Expired : Status;

    public bool IsPending => Status == ApprovalStatuses.Pending;

    /// <summary>Whether a person may decide it now: pending and not past its expiry.</summary>
    public bool IsLive(DateTimeOffset now) => IsPending && ExpiresAt > now;

    public void Approve(AccountId by, string? note, DateTimeOffset now) => Decide(ApprovalStatuses.Approved, by, note, null, now);

    public void Reject(AccountId by, string? note, DateTimeOffset now) => Decide(ApprovalStatuses.Rejected, by, note, null, now);

    /// <summary>Voids it; <paramref name="by"/> is <see langword="null"/> when the recheck job did it.</summary>
    public void Void(AccountId? by, string reason, DateTimeOffset now)
    {
        if (!ApprovalVoidReasons.All.Contains(reason))
        {
            throw new ArgumentException($"Unknown void reason '{reason}'.", nameof(reason));
        }

        Decide(ApprovalStatuses.Voided, by, null, reason, now);
    }

    private void Decide(string status, AccountId? by, string? note, string? voidReason, DateTimeOffset now)
    {
        if (!IsPending)
        {
            throw new InvalidOperationException($"The approval {Id} is {Status}, not pending.");
        }

        Status = status;
        DecidedBy = by;
        DecidedAt = now;
        Note = note;
        VoidReason = voidReason;
        UpdatedAt = now;
    }
}
