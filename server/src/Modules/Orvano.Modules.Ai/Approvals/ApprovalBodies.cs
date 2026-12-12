using System.Text.Json;
using System.Text.Json.Serialization;
using Orvano.Contracts;
using Orvano.Modules.Ai.AgentTokens;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Ai.Approvals;

/// <summary>A person's decision on an approval.</summary>
internal sealed class DecideApprovalRequest
{
    /// <summary>
    /// An optional note the agent can read when it polls: 1 to 500 characters after trimming, no control characters but
    /// a line feed. Left out or blank, no note.
    /// </summary>
    public string? Note { get; init; }
}

/// <summary>What a person sees of the waiting change: shown, never run. The server builds it; the agent writes none of it.</summary>
/// <param name="Lines">The lines of the change in run order (for a migration, its SQL statements).</param>
/// <param name="Destructive">Whether it drops data.</param>
/// <param name="ChangesRules">Whether it changes who may read or write rows.</param>
/// <param name="Affects">What it drops, or for a rules only change, the tables whose rules change.</param>
/// <param name="Warnings">The plan's own warnings, as plain sentences.</param>
internal sealed record ApprovalPreviewBody(
    IReadOnlyList<string> Lines,
    bool Destructive,
    bool ChangesRules,
    IReadOnlyList<string> Affects,
    IReadOnlyList<string> Warnings)
{
    public static ApprovalPreviewBody From(ApprovalPreview preview) =>
        new(preview.Lines, preview.Destructive, preview.ChangesRules, preview.Affects, preview.Warnings);

    public string ToJson() => JsonSerializer.Serialize(this, ApprovalJsonContext.Default.ApprovalPreviewBody);

    public static ApprovalPreviewBody FromJson(string json) =>
        JsonSerializer.Deserialize(json, ApprovalJsonContext.Default.ApprovalPreviewBody)
        ?? throw new InvalidOperationException("An approval holds no preview.");
}

/// <summary>The agent that asked.</summary>
/// <param name="Id">Its token; starts with <c>agt_</c>.</param>
/// <param name="Name">The token's name when it asked.</param>
/// <param name="Status">
/// The token now: <c>live</c>, <c>revoked</c>, <c>expired</c>, or <c>ended</c> when its row is gone (30 days after it
/// ended, or with its project's tokens). Only a <c>live</c> agent's approval can run.
/// </param>
internal sealed record ApprovalAgentBody(AgentTokenId Id, string Name, string Status);

/// <summary>A person, by ID, with their current name and email. To an agent, the name and email are always <see langword="null"/>.</summary>
/// <param name="Id">The account; starts with <c>acc_</c>.</param>
/// <param name="Name">Their current name, or <see langword="null"/> (account gone, or the caller is an agent).</param>
/// <param name="Email">Their current email, or <see langword="null"/> (account gone, or the caller is an agent).</param>
internal sealed record ApprovalIssuerBody(AccountId Id, string? Name, string? Email);

/// <summary>The person who decided, by ID and current name. To an agent, the name is always <see langword="null"/>.</summary>
/// <param name="Id">The account; starts with <c>acc_</c>.</param>
/// <param name="Name">Their current name, or <see langword="null"/> (account gone, or the caller is an agent).</param>
internal sealed record ApprovalDeciderBody(AccountId Id, string? Name);

/// <summary>A change an agent asked for that waits for, or got, a person's decision (spec 0061). Never holds its digest.</summary>
/// <param name="Id">The approval; starts with <c>apr_</c>.</param>
/// <param name="ProjectId">Its project.</param>
/// <param name="Kind">What waits: <c>migration</c>.</param>
/// <param name="TargetId">The waiting thing, such as the migration's <c>mig_</c> ID.</param>
/// <param name="Status">
/// <c>pending</c>, <c>approved</c> (it ran), <c>rejected</c>, <c>voided</c> (it can no longer run; see
/// <paramref name="VoidReason"/>) or <c>expired</c> (pending past <paramref name="ExpiresAt"/>).
/// </param>
/// <param name="Title">What it does, built by the server from the change itself.</param>
/// <param name="Reason">The agent's own words on why, or <see langword="null"/>. Shown as the agent's, never trusted.</param>
/// <param name="Preview">What would run.</param>
/// <param name="Agent">The agent that asked.</param>
/// <param name="IssuedBy">The person who issued the agent's token.</param>
/// <param name="Via"><c>mcp</c> or <c>api</c>: how the agent asked.</param>
/// <param name="CreatedAt">When it was asked for.</param>
/// <param name="ExpiresAt">Until when a person can approve it: the earlier of the plan's and the token's expiry.</param>
/// <param name="DecidedAt">When it was approved, rejected or voided, or <see langword="null"/>.</param>
/// <param name="DecidedBy">Who approved, rejected or voided it, or <see langword="null"/> (pending, or voided by Orvano itself).</param>
/// <param name="Note">The decider's note, or <see langword="null"/>.</param>
/// <param name="VoidReason">
/// Why it was voided, or <see langword="null"/>: <c>plan_missing</c>, <c>plan_applied</c>, <c>plan_expired</c>,
/// <c>plan_stale</c>, <c>plan_invalid</c>, <c>plan_changed</c>, <c>agent_revoked</c>, <c>agent_expired</c>,
/// <c>issuer_inactive</c>, <c>issuer_role</c> or <c>scope_missing</c>.
/// </param>
internal sealed record ApprovalBody(
    ApprovalId Id,
    ProjectId ProjectId,
    string Kind,
    string TargetId,
    string Status,
    string Title,
    string? Reason,
    ApprovalPreviewBody Preview,
    ApprovalAgentBody Agent,
    ApprovalIssuerBody IssuedBy,
    string Via,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? DecidedAt,
    ApprovalDeciderBody? DecidedBy,
    string? Note,
    string? VoidReason)
{
    /// <summary>The bodies of a page, with one directory call for the people and one read of the tokens.</summary>
    /// <param name="approvals">The approvals.</param>
    /// <param name="tokens">The agent tokens still on record, by ID.</param>
    /// <param name="accounts">The directory.</param>
    /// <param name="forAgent">Whether the caller is an agent, which sees no person's name or email.</param>
    /// <param name="now">The time the answer is made at.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public static async Task<IReadOnlyList<ApprovalBody>> ManyAsync(
        IReadOnlyList<Approval> approvals, IReadOnlyDictionary<AgentTokenId, AgentToken> tokens, IAccountDirectory accounts, bool forAgent,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        IReadOnlyDictionary<AccountId, AccountSummary> people = new Dictionary<AccountId, AccountSummary>();
        if (!forAgent)
        {
            var ids = approvals.Select(a => a.IssuedBy).Concat(approvals.Where(a => a.DecidedBy is not null).Select(a => a.DecidedBy!.Value)).Distinct().ToList();
            if (ids.Count > 0)
            {
                people = await accounts.GetManyAsync(ids, cancellationToken).ConfigureAwait(false);
            }
        }

        return [.. approvals.Select(a => From(a, tokens.GetValueOrDefault(a.AgentTokenId), people, now))];
    }

    private static ApprovalBody From(Approval approval, AgentToken? token, IReadOnlyDictionary<AccountId, AccountSummary> people, DateTimeOffset now)
    {
        var issuer = people.GetValueOrDefault(approval.IssuedBy);
        var decider = approval.DecidedBy is { } by ? new ApprovalDeciderBody(by, people.GetValueOrDefault(by)?.Name) : null;
        var agentStatus = token is null ? ApprovalAgentStatuses.Ended : token.StatusAt(now).ToName();
        return new ApprovalBody(approval.Id, approval.ProjectId, approval.Kind, approval.TargetDisplayId, approval.StatusAt(now), approval.Title, approval.Reason,
            ApprovalPreviewBody.FromJson(approval.Preview), new ApprovalAgentBody(approval.AgentTokenId, approval.AgentName, agentStatus),
            new ApprovalIssuerBody(approval.IssuedBy, issuer?.Name, issuer?.Email), approval.Via, approval.CreatedAt, approval.ExpiresAt,
            approval.DecidedAt, decider, approval.Note, approval.VoidReason);
    }
}

/// <summary>The agent status an approval shows when its token row is gone.</summary>
internal static class ApprovalAgentStatuses
{
    public const string Ended = "ended";
}

/// <summary>How many approvals wait.</summary>
/// <param name="Pending">The project's pending approvals not past their expiry.</param>
internal sealed record ApprovalCountBody(int Pending);

/// <summary>The JSON metadata of the stored approval preview and the approval jobs' payloads.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(ApprovalPreviewBody))]

internal sealed partial class ApprovalJsonContext : JsonSerializerContext;
