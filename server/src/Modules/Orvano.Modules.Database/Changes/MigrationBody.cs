using System.Text.Json;
using Orvano.Modules.Database.Schema;
using Orvano.Wire.Audit;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Changes;

/// <summary>A migration: its plan, and once applied, the version it made (spec 0028, "API surface").</summary>
/// <param name="Id">The migration's ID, <c>mig_…</c>.</param>
/// <param name="Status"><c>planned</c>, <c>applied</c>, or <c>expired</c> (planned and past <c>expires_at</c>).</param>
/// <param name="Stale">Whether it is planned on a schema version that is no longer current, so applying it answers <c>db.plan_stale</c>.</param>
/// <param name="Description">The note sent with the plan, or <see langword="null"/>.</param>
/// <param name="Operations">The operations, normalized.</param>
/// <param name="Sql">The SQL statements, in run order.</param>
/// <param name="Warnings">What could go wrong, per operation.</param>
/// <param name="Confirm">The names apply must confirm, sorted; empty when nothing is dropped.</param>
/// <param name="Destructive">Whether it drops a table or a column.</param>
/// <param name="Tables">The table names it touches, sorted.</param>
/// <param name="BaseVersion">The schema version it was planned on.</param>
/// <param name="Version">The schema version it made, or <see langword="null"/> until applied.</param>
/// <param name="PlannedBy">Who planned it.</param>
/// <param name="AppliedBy">Who applied it, or <see langword="null"/>.</param>
/// <param name="CreatedAt">When it was planned.</param>
/// <param name="ExpiresAt">Until when it can be applied.</param>
/// <param name="AppliedAt">When it was applied, or <see langword="null"/>.</param>
/// <param name="PendingApproval">
/// Set only in the answer of an agent's apply that must wait for a person (spec 0061): the approval it waits on. Nothing
/// was applied, and <paramref name="Status"/> stays <c>planned</c>. Otherwise <see langword="null"/>.
/// </param>
internal sealed record MigrationBody(
    MigrationId Id,
    string Status,
    bool Stale,
    string? Description,
    IReadOnlyList<MigrationOperation> Operations,
    IReadOnlyList<string> Sql,
    IReadOnlyList<MigrationWarning> Warnings,
    IReadOnlyList<string> Confirm,
    bool Destructive,
    IReadOnlyList<string> Tables,
    int BaseVersion,
    int? Version,
    AuditActor PlannedBy,
    AuditActor? AppliedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? AppliedAt,
    PendingApprovalBody? PendingApproval = null)
{
    public const string Planned = "planned";
    public const string Applied = "applied";
    public const string Expired = "expired";

    /// <summary>The body of a stored row, judged against the clock and the schema's current version.</summary>
    public static MigrationBody From(MigrationRecord record, DateTimeOffset now, int currentVersion)
    {
        ArgumentNullException.ThrowIfNull(record);
        var planned = record.Status == Planned;
        var expired = planned && record.ExpiresAt <= now;
        return new MigrationBody(
            record.Id,
            !planned ? Applied : expired ? Expired : Planned,
            planned && !expired && record.BaseVersion != currentVersion,
            record.Description,
            OperationsOf(record.OperationsJson),
            record.Statements,
            WarningsOf(record.WarningsJson),
            record.Confirm,
            record.Confirm.Count > 0,
            record.Tables,
            record.BaseVersion,
            record.Version,
            ActorOf(record.PlannedBy),
            record.AppliedBy is { } applied ? ActorOf(applied) : null,
            record.CreatedAt,
            record.ExpiresAt,
            record.AppliedAt);
    }

    public static string ToJson(IReadOnlyList<MigrationOperation> operations) => JsonSerializer.Serialize(operations, SchemaDocument.StorageOptions);

    public static string ToJson(IReadOnlyList<MigrationWarning> warnings) => JsonSerializer.Serialize(warnings, SchemaDocument.StorageOptions);

    public static IReadOnlyList<MigrationOperation> OperationsOf(string json) =>
        JsonSerializer.Deserialize<List<MigrationOperation>>(json, SchemaDocument.StorageOptions) ?? throw new JsonException("Stored operations are null.");

    public static IReadOnlyList<MigrationWarning> WarningsOf(string json) =>
        JsonSerializer.Deserialize<List<MigrationWarning>>(json, SchemaDocument.StorageOptions) ?? throw new JsonException("Stored warnings are null.");

    private static AuditActor ActorOf(StoredActor actor)
    {
        if (!AuditActorTypeNames.TryFromName(actor.Type, out var type))
        {
            throw new InvalidOperationException($"A migration row has the unknown actor type '{actor.Type}'.");
        }

        if (!type.HasId() || actor.Id is not { } id)
        {
            return new AuditActor(type, null, null);
        }

        var prefixed = type switch
        {
            AuditActorType.Account => AccountId.From(id).ToString(),
            AuditActorType.User => UserId.From(id).ToString(),
            AuditActorType.ApiKey => ApiKeyId.From(id).ToString(),
            AuditActorType.Agent => AgentTokenId.From(id).ToString(),
            AuditActorType.Function => FunctionId.From(id).ToString(),
            _ => null,
        };
        return new AuditActor(type, prefixed, actor.Name);
    }
}

/// <summary>The approval an agent's apply waits on (spec 0061).</summary>
/// <param name="Id">The approval; starts with <c>apr_</c>. Poll it with <c>approval.get</c>, or list yours with <c>approval.list</c>.</param>
/// <param name="Status">Always <c>pending</c> in an apply's answer.</param>
/// <param name="ExpiresAt">Until when a person can approve it: the earlier of the plan's and the agent token's expiry.</param>
internal sealed record PendingApprovalBody(ApprovalId Id, string Status, DateTimeOffset ExpiresAt);
