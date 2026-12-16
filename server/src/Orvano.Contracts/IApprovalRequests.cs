using Orvano.Wire.Errors;
using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// The approval queue (spec 0061), implemented by the Ai module. A module whose change an agent may not make alone asks it
/// for an approval at the point it would refuse, inside the agent's own request, instead of refusing.
/// </summary>
public interface IApprovalRequests
{
    /// <summary>
    /// Records a pending approval for the calling agent in its own Ai transaction, with <c>approval.requested</c> and its
    /// audit row, or answers the agent's pending approval of the same target when it already has one (nothing written).
    /// Honors the request's dry run. Throws an <c>ApiException</c> with <c>approval.limit_reached</c> at the project's limit.
    /// Must be called only for an agent caller in a project.
    /// </summary>
    /// <param name="request">What waits, as the owning module describes it.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task<ApprovalTicket> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken);
}

/// <summary>What an owning module hands the queue: a server built title, a display snapshot and a digest of the target.</summary>
/// <param name="Kind">The kind of target, such as <c>migration</c>; an <see cref="IApprovalTarget"/> with this kind must exist.</param>
/// <param name="TargetId">The target's ID (for a migration, the <c>mig</c> ID's value).</param>
/// <param name="TargetDisplayId">The target's prefixed ID, such as <c>mig_…</c>.</param>
/// <param name="Title">The title, built from the target, never from the agent's text; 1 to 300 characters.</param>
/// <param name="Reason">The agent's own reason, already checked, or <see langword="null"/>.</param>
/// <param name="Preview">What a person sees.</param>
/// <param name="Digest">The 32 byte SHA-256 fingerprint the target checks again when it runs.</param>
/// <param name="TargetExpiresAt">When the target itself expires; the approval expires at the earlier of this and the token's expiry.</param>
/// <param name="Agent">The calling agent, as the request's own identify stage checked it.</param>
public sealed record ApprovalRequest(
    string Kind,
    Guid TargetId,
    string TargetDisplayId,
    string Title,
    string? Reason,
    ApprovalPreview Preview,
    byte[] Digest,
    DateTimeOffset TargetExpiresAt,
    ApprovalAgent Agent);

/// <summary>The agent asking (spec 0061, AC-3), read by the owning module from the request so the queue needs no HTTP context.</summary>
/// <param name="TokenId">The agent token.</param>
/// <param name="Name">The token's name.</param>
/// <param name="IssuedBy">The account that issued the token.</param>
/// <param name="ExpiresAt">When the token expires.</param>
/// <param name="Via"><c>mcp</c> when the request came through <c>/mcp</c>, else <c>api</c>.</param>
public sealed record ApprovalAgent(AgentTokenId TokenId, string Name, AccountId IssuedBy, DateTimeOffset ExpiresAt, string Via);

/// <summary>The display snapshot of a target: shown to people, never run.</summary>
/// <param name="Lines">The lines shown in a monospaced block (for a migration, its SQL statements in run order).</param>
/// <param name="Destructive">Whether it drops data.</param>
/// <param name="ChangesRules">Whether it changes permission rules.</param>
/// <param name="Affects">What it drops, or for a rules only change, the tables whose rules change.</param>
/// <param name="Warnings">The target's own warnings, as plain messages.</param>
public sealed record ApprovalPreview(
    IReadOnlyList<string> Lines,
    bool Destructive,
    bool ChangesRules,
    IReadOnlyList<string> Affects,
    IReadOnlyList<string> Warnings);

/// <summary>The queue's answer to a request.</summary>
/// <param name="Id">The approval.</param>
/// <param name="Status">Its status, <c>pending</c>.</param>
/// <param name="ExpiresAt">Until when a person can approve it.</param>
/// <param name="Created">Whether this call made it (false when the agent's pending approval of the target was answered).</param>
public sealed record ApprovalTicket(ApprovalId Id, string Status, DateTimeOffset ExpiresAt, bool Created);

/// <summary>
/// One kind of target an approval can run (spec 0061), implemented by the module that owns it; the Ai module picks it by
/// <see cref="Kind"/>.
/// </summary>
public interface IApprovalTarget
{
    /// <summary>The kind, such as <c>migration</c>.</summary>
    string Kind { get; }

    /// <summary>The scope the requesting agent token must still hold when the approval runs, such as <c>database.write</c>.</summary>
    string RequiredScope { get; }

    /// <summary>Whether the target could still run as recorded, without running it or taking its run locks.</summary>
    /// <param name="projectId">The project.</param>
    /// <param name="targetId">The target's ID.</param>
    /// <param name="digest">The digest recorded at request time.</param>
    /// <param name="approvalId">The approval asking: a target that already ran under it answers <see cref="ApprovalTargetCheck.RanUnder"/>.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    Task<ApprovalTargetCheck> CheckAsync(ProjectId projectId, Guid targetId, byte[] digest, ApprovalId approvalId, CancellationToken cancellationToken);

    /// <summary>
    /// Runs the target once, in its own transaction, as the current request's caller (the approving person), checking it
    /// again under its own locks and against <see cref="ApprovalRun.Digest"/>. Honors the request's dry run. A failure that
    /// is not the target's fault (a statement failing) may throw an <c>ApiException</c>.
    /// </summary>
    /// <param name="run">What to run.</param>
    /// <param name="cancellationToken">Cancels the run.</param>
    Task<ApprovalRunResult> RunAsync(ApprovalRun run, CancellationToken cancellationToken);
}

/// <summary>What the Ai module asks a target to run.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="OrganizationId">The project's organization.</param>
/// <param name="TargetId">The target's ID.</param>
/// <param name="Digest">The digest recorded at request time.</param>
/// <param name="ApprovalId">The approval being run; the target records it with its change (for a migration, on <c>migration.applied</c>).</param>
public sealed record ApprovalRun(ProjectId ProjectId, OrganizationId OrganizationId, Guid TargetId, byte[] Digest, ApprovalId ApprovalId);

/// <summary>Whether a target can still run: <see cref="VoidReason"/> is <see langword="null"/> when it can.</summary>
/// <param name="VoidReason">Why it cannot, such as <c>plan_stale</c>, or <see langword="null"/>.</param>
/// <param name="Detail">A sentence for people, or <see langword="null"/>.</param>
public sealed record ApprovalTargetCheck(string? VoidReason, string? Detail)
{
    /// <summary>The target can still run.</summary>
    public static ApprovalTargetCheck Runnable { get; } = new(null, null);

    /// <summary>
    /// Whether the target already ran under the asking approval (its change committed, the approval's own commit did not):
    /// the approval is healed to approved with <see cref="RanBy"/> and <see cref="RanAt"/>, never voided.
    /// </summary>
    public bool Ran { get; init; }

    /// <summary>The person whose approve ran it, when <see cref="Ran"/>.</summary>
    public AccountId? RanBy { get; init; }

    /// <summary>When it ran, when <see cref="Ran"/>.</summary>
    public DateTimeOffset? RanAt { get; init; }

    /// <summary>The target already ran under the asking approval, by <paramref name="by"/> at <paramref name="at"/>.</summary>
    /// <param name="by">The approving person, or <see langword="null"/> when the run did not record one.</param>
    /// <param name="at">When it ran.</param>
    public static ApprovalTargetCheck RanUnder(AccountId? by, DateTimeOffset at) => new(null, null) { Ran = true, RanBy = by, RanAt = at };
}

/// <summary>The outcome of <see cref="IApprovalTarget.RunAsync"/>: exactly one of ran, void or refused.</summary>
/// <param name="Ran">Whether the target ran (its change committed, or in a dry run would have).</param>
/// <param name="VoidReason">Why it can never run as recorded (the approval is voided), or <see langword="null"/>.</param>
/// <param name="Error">A refusal that leaves the approval pending (a busy lock, the project gone), or <see langword="null"/>.</param>
/// <param name="Detail">The void or refusal sentence.</param>
/// <param name="RetryAfterSeconds">The refusal's <c>Retry-After</c>, or <see langword="null"/>.</param>
public sealed record ApprovalRunResult(bool Ran, string? VoidReason, ErrorDefinition? Error, string? Detail, int? RetryAfterSeconds)
{
    /// <summary>The target ran.</summary>
    public static ApprovalRunResult Done { get; } = new(true, null, null, null, null);

    /// <summary>The target can never run as recorded.</summary>
    public static ApprovalRunResult Void(string reason, string detail) => new(false, reason, null, detail, null);

    /// <summary>The target did not run this time, and may later.</summary>
    public static ApprovalRunResult Refused(ErrorDefinition error, string detail, int? retryAfterSeconds = null) => new(false, null, error, detail, retryAfterSeconds);
}

/// <summary>Why an approval can no longer run (spec 0061, AC-9 and AC-10): the values of <c>void_reason</c>.</summary>
public static class ApprovalVoidReasons
{
    /// <summary><c>plan_missing</c>.</summary>
    public const string PlanMissing = "plan_missing";

    /// <summary><c>plan_applied</c>.</summary>
    public const string PlanApplied = "plan_applied";

    /// <summary><c>plan_expired</c>.</summary>
    public const string PlanExpired = "plan_expired";

    /// <summary><c>plan_stale</c>.</summary>
    public const string PlanStale = "plan_stale";

    /// <summary><c>plan_invalid</c>.</summary>
    public const string PlanInvalid = "plan_invalid";

    /// <summary><c>plan_changed</c>.</summary>
    public const string PlanChanged = "plan_changed";

    /// <summary><c>agent_revoked</c>.</summary>
    public const string AgentRevoked = "agent_revoked";

    /// <summary><c>agent_expired</c>.</summary>
    public const string AgentExpired = "agent_expired";

    /// <summary><c>issuer_inactive</c>.</summary>
    public const string IssuerInactive = "issuer_inactive";

    /// <summary><c>issuer_role</c>.</summary>
    public const string IssuerRole = "issuer_role";

    /// <summary><c>scope_missing</c>.</summary>
    public const string ScopeMissing = "scope_missing";

    /// <summary><c>target_missing</c> (spec 0067): the delete's target was deleted by someone else.</summary>
    public const string TargetMissing = "target_missing";

    /// <summary><c>target_changed</c> (spec 0067): the delete's target is no longer what the person was shown.</summary>
    public const string TargetChanged = "target_changed";

    /// <summary>Every reason.</summary>
    public static IReadOnlyList<string> All { get; } =
        [PlanMissing, PlanApplied, PlanExpired, PlanStale, PlanInvalid, PlanChanged, AgentRevoked, AgentExpired, IssuerInactive, IssuerRole, ScopeMissing,
            TargetMissing, TargetChanged];
}

/// <summary>The kinds of target an approval can hold (spec 0061; spec 0067, 0090 and 0094 add the deletes); a new kind is added here and in the table's check.</summary>
public static class ApprovalKinds
{
    /// <summary><c>migration</c>: a planned schema migration.</summary>
    public const string Migration = "migration";

    /// <summary><c>bucket_delete</c>: deleting a bucket and its files.</summary>
    public const string BucketDelete = "bucket_delete";

    /// <summary><c>function_delete</c>: deleting a function with its builds, deployments and triggers.</summary>
    public const string FunctionDelete = "function_delete";

    /// <summary><c>site_delete</c>: deleting a site with its deployments, files and GitHub link (spec 0090).</summary>
    public const string SiteDelete = "site_delete";

    /// <summary><c>database_delete</c>: deleting a database with its tables, rows, migrations and SQL console login (spec 0094).</summary>
    public const string DatabaseDelete = "database_delete";

    /// <summary>Every kind.</summary>
    public static IReadOnlyList<string> All { get; } = [Migration, BucketDelete, FunctionDelete, SiteDelete, DatabaseDelete];

    /// <summary>Whether the kind is a delete, whose target's own delete event settles it (spec 0067, AC-13).</summary>
    public static bool IsDelete(string kind) => kind is BucketDelete or FunctionDelete or SiteDelete or DatabaseDelete;
}

/// <summary>How long a target waits for a person (spec 0067).</summary>
public static class ApprovalLifetimes
{
    /// <summary>A delete request waits 24 hours, or less when the agent token ends sooner.</summary>
    public static TimeSpan Delete { get; } = TimeSpan.FromHours(24);
}

/// <summary>The digest of a delete request (spec 0067, AC-11).</summary>
public static class ApprovalDigests
{
    /// <summary>
    /// The SHA-256 of the UTF-8 JSON array <c>["orvano.&lt;kind&gt;.v1", ...parts]</c>: the parts are what the person was
    /// shown, so a target whose parts changed no longer matches.
    /// </summary>
    /// <param name="kind">The approval kind.</param>
    /// <param name="parts">The target's parts: strings, numbers or <see langword="null"/>.</param>
    public static byte[] OfDelete(string kind, params object?[] parts)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        ArgumentNullException.ThrowIfNull(parts);
        using var buffer = new System.IO.MemoryStream();
        using (var json = new System.Text.Json.Utf8JsonWriter(buffer))
        {
            json.WriteStartArray();
            json.WriteStringValue($"orvano.{kind}.v1");
            foreach (var part in parts)
            {
                switch (part)
                {
                    case null:
                        json.WriteNullValue();
                        break;
                    case string text:
                        json.WriteStringValue(text);
                        break;
                    case long number:
                        json.WriteNumberValue(number);
                        break;
                    case int number:
                        json.WriteNumberValue(number);
                        break;
                    default:
                        throw new ArgumentException($"A digest part is a string, a whole number or null, not {part.GetType().Name}.", nameof(parts));
                }
            }

            json.WriteEndArray();
        }

        return System.Security.Cryptography.SHA256.HashData(buffer.ToArray());
    }

    /// <summary>Whether two digests are equal, in fixed time.</summary>
    public static bool Matches(byte[] digest, byte[] expected) =>
        digest.Length == expected.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(digest, expected);
}

/// <summary>The rule for an agent's reason and a person's note (spec 0061, AC-2 and AC-7).</summary>
public static class ApprovalText
{
    /// <summary>The longest reason or note, in characters after trimming.</summary>
    public const int MaxLength = 500;

    /// <summary>
    /// Left out or blank is none; else 1 to 500 characters after trimming, with no control character but a line feed.
    /// Answers the trimmed text, or the sentence that says why it is refused.
    /// </summary>
    /// <param name="text">The text sent.</param>
    /// <param name="field">The field's wire name, for the sentence.</param>
    public static (string? Text, string? Error) Check(string? text, string field)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return (null, null);
        }

        if (trimmed.Length > MaxLength)
        {
            return (null, $"{field} is at most {MaxLength} characters.");
        }

        return trimmed.Any(c => char.IsControl(c) && c != '\n')
            ? (null, $"{field} may hold no control characters other than a line feed.")
            : (trimmed, null);
    }
}
