using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>
/// Reads and writes an ID as its prefixed string. A value that is not an ID of type <typeparamref name="T"/> throws
/// <see cref="JsonException"/> with a message that never repeats the value. AOT safe: no reflection.
/// </summary>
/// <typeparam name="T">The ID type.</typeparam>
public sealed class OrvanoIdJsonConverter<T> : JsonConverter<T>
    where T : struct, IOrvanoId<T>
{
    /// <inheritdoc />
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException($"Expected {T.KindWithArticle} ID as a string.");
        }

        return Parse(reader.GetString());
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(OrvanoId.Format(T.Prefix, value.Value));
    }

    /// <inheritdoc />
    public override T ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        Parse(reader.GetString());

    /// <inheritdoc />
    public override void WriteAsPropertyName(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WritePropertyName(OrvanoId.Format(T.Prefix, value.Value));
    }

    private static T Parse(string? text) =>
        OrvanoId.TryParse<T>(text, out var id, out var error) ? id : throw new JsonException(error.Describe());
}
