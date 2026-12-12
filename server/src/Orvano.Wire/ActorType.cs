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

    /// <summary>A guest: a caller with no credential, writing rows a table's rules let guests write (spec 0032). Has no actor ID.</summary>
    [JsonStringEnumMemberName("anonymous")]
    Anonymous,

    /// <summary>A deployed function calling Orvano with the short lived key of one of its calls (spec 0062). Its ID is the function's.</summary>
    [JsonStringEnumMemberName("function")]
    Function,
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
        ActorType.Anonymous => "anonymous",
        ActorType.Function => "function",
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
        "anonymous" => ActorType.Anonymous,
        "function" => ActorType.Function,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown actor type."),
    };
}
