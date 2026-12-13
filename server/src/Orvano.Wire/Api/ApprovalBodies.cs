using Orvano.Wire.Ids;

namespace Orvano.Wire.Api;

/// <summary>The approval an agent's change waits on (spec 0061; spec 0067 adds the deletes).</summary>
/// <param name="Id">The approval; starts with <c>apr_</c>. Poll it with <c>approval.get</c>, or list yours with <c>approval.list</c>.</param>
/// <param name="Status">Always <c>pending</c> in the answer that made it.</param>
/// <param name="ExpiresAt">Until when a person can approve it: the earlier of the target's and the agent token's expiry.</param>
public sealed record PendingApprovalBody(ApprovalId Id, string Status, DateTimeOffset ExpiresAt);

/// <summary>An agent's request that a person delete something (spec 0067).</summary>
public sealed class DeleteApprovalRequest
{
    /// <summary>Why the agent asks, shown to the person who decides: at most 500 characters, no control characters but a line feed. Optional.</summary>
    public string? Reason { get; init; }
}

/// <summary>What asking for a delete answers (spec 0067): nothing is deleted until a person approves.</summary>
/// <param name="PendingApproval">The approval the delete waits on.</param>
public sealed record DeleteRequestAnswer(PendingApprovalBody PendingApproval);
