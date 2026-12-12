using System.Text.Json;
using System.Text.Json.Serialization;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Calls;

/// <summary>How a direct call's body is written (spec 0062, AC-9).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FunctionBodyEncoding>))]
internal enum FunctionBodyEncoding
{
    /// <summary>The body is text.</summary>
    [JsonStringEnumMemberName("utf8")]
    Utf8,

    /// <summary>The body is base64 of its bytes.</summary>
    [JsonStringEnumMemberName("base64")]
    Base64,
}

/// <summary>What a direct call answered (spec 0062, AC-9). A dry run answers it with the run, status, headers and body null.</summary>
/// <param name="RunId">The run, or null for a dry run.</param>
/// <param name="Status">The function's status, or null for a dry run.</param>
/// <param name="Headers">The function's headers as AC-6 filters and redacts them, a repeated header joined with <c>, </c>; null for a dry run.</param>
/// <param name="Body">The function's body, or null for a dry run.</param>
/// <param name="BodyEncoding"><c>utf8</c> when the body's bytes are valid UTF-8, else <c>base64</c>.</param>
/// <param name="DurationMs">How long the executor took, cold start included.</param>
/// <param name="ColdStart">Whether a new container was started.</param>
internal sealed record FunctionCallResult(
    RunId? RunId,
    int? Status,
    FunctionHeaders? Headers,
    string? Body,
    FunctionBodyEncoding BodyEncoding,
    long DurationMs,
    bool ColdStart);

/// <summary>HTTP headers by name, each value a string.</summary>
[FreeFormObject]
[JsonConverter(typeof(FunctionHeadersConverter))]
internal sealed class FunctionHeaders(IReadOnlyDictionary<string, string> values)
{
    /// <summary>The headers.</summary>
    public IReadOnlyDictionary<string, string> Values { get; } = values;
}

/// <summary>Reads and writes <see cref="FunctionHeaders"/> as a JSON object of strings.</summary>
internal sealed class FunctionHeadersConverter : JsonConverter<FunctionHeaders>
{
    public override FunctionHeaders Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("headers is a JSON object of strings.");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString()!;
            if (!reader.Read() || reader.TokenType != JsonTokenType.String)
            {
                throw new JsonException("Each header value is a string.");
            }

            if (!values.TryAdd(name, reader.GetString()!))
            {
                throw new JsonException("A header name appears twice.");
            }
        }

        return new FunctionHeaders(values);
    }

    public override void Write(Utf8JsonWriter writer, FunctionHeaders value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        writer.WriteStartObject();
        foreach (var (name, text) in value.Values)
        {
            writer.WriteString(name, text);
        }

        writer.WriteEndObject();
    }
}
