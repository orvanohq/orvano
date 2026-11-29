using System.Text.Json.Serialization;

namespace Orvano.Wire;

/// <summary>What kind of caller made a change. Stored and sent as the lowercase snake_case name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ActorType>))]
public enum ActorType
{
    /// <summary>Orvano itself, such as a background job. Has no actor ID.</summary>
    [JsonStringEnumMemberName("system")]
    System,

    /// <summary>A person signed in to the console.</summary>
    [JsonStringEnumMemberName("account")]
    Account,

    /// <summary>An end user of a project.</summary>
    [JsonStringEnumMemberName("user")]
    User,

    /// <summary>A server or client API key.</summary>
    [JsonStringEnumMemberName("api_key")]
    ApiKey,

    /// <summary>A coding agent holding an agent token.</summary>
    [JsonStringEnumMemberName("agent")]
    Agent,
}

/// <summary>Converts <see cref="ActorType"/> to and from its stored name.</summary>
public static class ActorTypeNames
{
    /// <summary>The stored name, such as <c>api_key</c>.</summary>
    public static string ToName(this ActorType type) => type switch
    {
        ActorType.System => "system",
        ActorType.Account => "account",
        ActorType.User => "user",
        ActorType.ApiKey => "api_key",
        ActorType.Agent => "agent",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown actor type."),
    };

    /// <summary>The actor type for a stored name.</summary>
    public static ActorType FromName(string name) => name switch
    {
        "system" => ActorType.System,
        "account" => ActorType.Account,
        "user" => ActorType.User,
        "api_key" => ActorType.ApiKey,
        "agent" => ActorType.Agent,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown actor type."),
    };
}
