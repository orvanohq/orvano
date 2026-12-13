using System.Text.Json;
using System.Text.Json.Serialization;
using Orvano.Infrastructure.Api.Contract;

namespace Orvano.Modules.Logs.Search;

/// <summary>One entry of a project's log stream (spec 0065, "API surface"). Every member is always sent, null when empty.</summary>
/// <param name="Id">The entry's place in the stream, as a string.</param>
/// <param name="At">When it happened: a request's start, a function line's time, a run's end.</param>
/// <param name="Service"><c>api</c>, <c>functions</c> or <c>logs</c>.</param>
/// <param name="Level"><c>debug</c>, <c>info</c>, <c>warn</c> or <c>error</c>.</param>
/// <param name="Message">The entry's text, with credentials replaced by <c>[redacted]</c>.</param>
/// <param name="RequestId">The request it belongs to (<c>req_</c>), or null.</param>
/// <param name="Fields">A structured function line's other members, or null.</param>
/// <param name="Method">A request's HTTP method.</param>
/// <param name="Route">A request's route template, never the path as sent.</param>
/// <param name="Operation">A request's operation name, such as <c>table.list_rows</c>; null on <c>/fn</c>.</param>
/// <param name="Status">A request's status, or an <c>ok</c> run's status.</param>
/// <param name="DurationMs">How long a request or a run took.</param>
/// <param name="ErrorCode">A request's problem code.</param>
/// <param name="ActorType">Who called: <c>account</c>, <c>user</c>, <c>api_key</c>, <c>agent</c>, <c>function</c> or <c>anonymous</c>.</param>
/// <param name="ActorId">The caller's prefixed ID, or null.</param>
/// <param name="FunctionId">The function (<c>fnc_</c>) of a function entry.</param>
/// <param name="RunId">The run (<c>run_</c>) of a function entry.</param>
/// <param name="Stream">A function line's stream: <c>stdout</c> or <c>stderr</c>.</param>
/// <param name="Outcome">A run end entry's outcome, such as <c>ok</c> or <c>timeout</c>.</param>
internal sealed record LogEntry(
    string Id,
    DateTimeOffset At,
    string Service,
    string Level,
    string Message,
    string? RequestId,
    LogFields? Fields,
    string? Method,
    string? Route,
    string? Operation,
    int? Status,
    int? DurationMs,
    string? ErrorCode,
    string? ActorType,
    string? ActorId,
    string? FunctionId,
    string? RunId,
    string? Stream,
    string? Outcome);

/// <summary>A structured function line's members other than its message and level.</summary>
[FreeFormObject]
[JsonConverter(typeof(LogFieldsConverter))]
internal sealed class LogFields(JsonElement value)
{
    /// <summary>The members as JSON.</summary>
    public JsonElement Value { get; } = value;
}

/// <summary>Reads and writes <see cref="LogFields"/> as the plain object it holds.</summary>
internal sealed class LogFieldsConverter : JsonConverter<LogFields>
{
    public override LogFields Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = JsonElement.ParseValue(ref reader);
        return value.ValueKind == JsonValueKind.Object ? new LogFields(value) : throw new JsonException("fields is a JSON object.");
    }

    public override void Write(Utf8JsonWriter writer, LogFields value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        value.Value.WriteTo(writer);
    }
}
