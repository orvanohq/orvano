using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Json;

/// <summary>
/// Writes a timestamp as UTC with six fraction digits and a <c>Z</c> (<c>2026-11-29T15:04:05.123456Z</c>). Reads any
/// ISO 8601 date and time that carries <c>Z</c> or an offset, and refuses one without.
/// </summary>
public sealed class UtcTimestampConverter : JsonConverter<DateTimeOffset>
{
    /// <summary>The written format.</summary>
    public const string Format = "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'";

    /// <inheritdoc />
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("A timestamp must be a string.");
        }

        var text = reader.GetString() ?? "";
        if (!HasZone(text) || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var value))
        {
            throw new JsonException("A timestamp must be ISO 8601 with Z or an offset.");
        }

        return value.ToUniversalTime();
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.ToUniversalTime().ToString(Format, CultureInfo.InvariantCulture));
    }

    // The zone sits after the time: a trailing Z, or a sign followed by hh:mm or hhmm after the 'T'.
    private static bool HasZone(string text)
    {
        var t = text.IndexOfAny(['T', 't']);
        if (t < 0 || text.Length < t + 3)
        {
            return false;
        }

        if (text[^1] is 'Z' or 'z')
        {
            return true;
        }

        var time = text.AsSpan(t + 1);
        return time.LastIndexOfAny('+', '-') is var sign and > 0 && time.Length - sign is 6 or 5 or 3;
    }
}
