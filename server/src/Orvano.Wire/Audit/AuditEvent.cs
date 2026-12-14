using System.Text.Json;
using System.Text.Json.Serialization;
using Orvano.Wire.Ids;

namespace Orvano.Wire.Audit;

/// <summary>
/// One row of the audit log (spec 0014): who changed what, to what, from where and when. Rows are never changed, and
/// they outlive what they describe: a deleted project's ID and a removed member's stored name still read back.
/// </summary>
/// <param name="Id">The event's ID, <c>aud_…</c>.</param>
/// <param name="OccurredAt">When the change happened, in UTC.</param>
/// <param name="Actor">Who made the change.</param>
/// <param name="Action">What was done: the event type, such as <c>api_key.created</c>.</param>
/// <param name="Target">What the change was made to.</param>
/// <param name="OrganizationId">The organization the change belongs to, or <see langword="null"/> for an instance change.</param>
/// <param name="ProjectId">The project the change belongs to, or <see langword="null"/>. The project may since have been deleted.</param>
/// <param name="Diff">The changed fields before and after, or <see langword="null"/> when none were recorded.</param>
/// <param name="Ip">The caller's IP address as text, with no mask suffix, or <see langword="null"/>.</param>
/// <param name="RequestId">The request that made the change, <c>req_…</c>, or <see langword="null"/> for a job.</param>
/// <param name="McpTool">
/// The MCP tool whose call wrote this row (<c>delete_bucket</c>), or <see langword="null"/> for a call straight to the API
/// and for every caller but an agent (spec 0080).
/// </param>
public sealed record AuditEvent(
    AuditEventId Id,
    DateTimeOffset OccurredAt,
    AuditActor Actor,
    string Action,
    AuditTarget Target,
    OrganizationId? OrganizationId,
    ProjectId? ProjectId,
    AuditDiffBody? Diff,
    string? Ip,
    RequestId? RequestId,
    string? McpTool);

/// <summary>Who made an audited change.</summary>
/// <param name="Type">The kind of caller.</param>
/// <param name="Id">
/// The caller's prefixed ID (<c>acc_</c>, <c>usr_</c>, <c>key_</c> or <c>agt_</c>), or <see langword="null"/> for
/// <c>system</c> and <c>anonymous</c>.
/// </param>
/// <param name="Name">The caller's name when the change was made, such as an email or a key's name, or <see langword="null"/>.</param>
public sealed record AuditActor(AuditActorType Type, string? Id, string? Name);

/// <summary>What an audited change was made to.</summary>
/// <param name="Type">The kind of thing, such as <c>project</c> or <c>api_key</c>.</param>
/// <param name="Id">Its prefixed ID or name, or <see langword="null"/>.</param>
public sealed record AuditTarget(string Type, string? Id);

/// <summary>The fields an audited change touched, with their values before and after.</summary>
/// <param name="Before">The fields before the change, or <see langword="null"/> when the thing was created.</param>
/// <param name="After">The fields after the change, or <see langword="null"/> when the thing was removed.</param>
public sealed record AuditDiffBody(JsonElement? Before, JsonElement? After);

/// <summary>
/// The kind of caller on an audit row. It is <see cref="ActorType"/> plus <c>anonymous</c>, a caller nobody identified
/// (a failed sign in); <see cref="ActorType"/> itself never gains that member, so no event can carry it.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<AuditActorType>))]
public enum AuditActorType
{
    /// <summary>Orvano itself, such as a background job. Has no ID or name.</summary>
    [JsonStringEnumMemberName("system")]
    System,

    /// <summary>A person signed in to the console (<c>acc_</c>).</summary>
    [JsonStringEnumMemberName("account")]
    Account,

    /// <summary>An end user of a project (<c>usr_</c>).</summary>
    [JsonStringEnumMemberName("user")]
    User,

    /// <summary>A server or client API key (<c>key_</c>).</summary>
    [JsonStringEnumMemberName("api_key")]
    ApiKey,

    /// <summary>A coding agent holding an agent token (<c>agt_</c>).</summary>
    [JsonStringEnumMemberName("agent")]
    Agent,

    /// <summary>A caller nobody identified, such as a failed sign in. Has no ID or name.</summary>
    [JsonStringEnumMemberName("anonymous")]
    Anonymous,

    /// <summary>A deployed function calling with the key of one of its calls (<c>fnc_</c>, spec 0062).</summary>
    [JsonStringEnumMemberName("function")]
    Function,
}

/// <summary>Converts <see cref="AuditActorType"/> to and from its stored name.</summary>
public static class AuditActorTypeNames
{
    /// <summary>Every stored name, in the order of <see cref="AuditActorType"/>.</summary>
    public static IReadOnlyList<string> All { get; } = ["system", "account", "user", "api_key", "agent", "anonymous", "function"];

    /// <summary>The stored name, such as <c>api_key</c>.</summary>
    public static string ToName(this AuditActorType type) => type switch
    {
        AuditActorType.System => "system",
        AuditActorType.Account => "account",
        AuditActorType.User => "user",
        AuditActorType.ApiKey => "api_key",
        AuditActorType.Agent => "agent",
        AuditActorType.Anonymous => "anonymous",
        AuditActorType.Function => "function",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown audit actor type."),
    };

    /// <summary>The actor type for a stored name, or <see langword="false"/> when the name is unknown.</summary>
    public static bool TryFromName(string? name, out AuditActorType type)
    {
        (var found, type) = name switch
        {
            "system" => (true, AuditActorType.System),
            "account" => (true, AuditActorType.Account),
            "user" => (true, AuditActorType.User),
            "api_key" => (true, AuditActorType.ApiKey),
            "agent" => (true, AuditActorType.Agent),
            "anonymous" => (true, AuditActorType.Anonymous),
            "function" => (true, AuditActorType.Function),
            _ => (false, default),
        };
        return found;
    }

    /// <summary>Whether a row of this type carries an actor ID: every type but <c>system</c> and <c>anonymous</c>.</summary>
    public static bool HasId(this AuditActorType type) => type is not (AuditActorType.System or AuditActorType.Anonymous);
}
