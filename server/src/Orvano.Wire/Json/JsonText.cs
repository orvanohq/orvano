using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace Orvano.Wire.Json;

/// <summary>
/// Parses JSON that comes from outside and refuses text nobody can read. The parser takes a <c>\u</c> escape of half a
/// surrogate pair, and bytes that are not UTF-8 inside a string, and only reading that string or name fails, with an
/// <see cref="InvalidOperationException"/> far from the parse. Here both are a <see cref="JsonException"/> at the parse,
/// so the place that refuses bad JSON refuses them too. <see cref="HoldsNull"/> and <see cref="NumbersFit"/> find what is
/// JSON but what Postgres cannot keep, for a value stored as sent.
/// </summary>
public static class JsonText
{
    /// <summary>The most digits before the point of a number in <c>jsonb</c>.</summary>
    public const int MaxWholeDigits = 131_072;

    /// <summary>The most digits after the point of a number in <c>jsonb</c>.</summary>
    public const int MaxFractionDigits = 16_383;

    private const string Unreadable = "A string or a name holds half a surrogate pair or bytes that are not UTF-8.";

    /// <summary>Parses <paramref name="json"/>; a <see cref="JsonException"/> when it is not JSON or its text cannot be read.</summary>
    /// <param name="json">The JSON as UTF-8.</param>
    /// <param name="options">The parse options.</param>
    /// <returns>The document, whose every string and name can be read.</returns>
    public static JsonDocument Parse(ReadOnlyMemory<byte> json, JsonDocumentOptions options = default)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, options);
        }
        catch (InvalidOperationException)
        {
            // The repeated name check reads every name.
            throw new JsonException(Unreadable);
        }

        if (MayBeBroken(json.Span) && !IsWhole(document.RootElement))
        {
            document.Dispose();
            throw new JsonException(Unreadable);
        }

        return document;
    }

    /// <summary>Parses <paramref name="json"/>; a <see cref="JsonException"/> when it is not JSON or its text cannot be read.</summary>
    /// <param name="json">The JSON as text.</param>
    /// <param name="options">The parse options.</param>
    /// <returns>The document, whose every string and name can be read.</returns>
    public static JsonDocument Parse(string json, JsonDocumentOptions options = default)
    {
        ArgumentNullException.ThrowIfNull(json);
        return Parse(Encoding.UTF8.GetBytes(json), options);
    }

    /// <summary>Reads the value <paramref name="reader"/> is at, for a converter that keeps the JSON as sent; a <see cref="JsonException"/> when its text cannot be read.</summary>
    /// <param name="reader">The reader, left at the value's end.</param>
    /// <returns>The value, whose every string and name can be read.</returns>
    public static JsonElement ParseValue(ref Utf8JsonReader reader)
    {
        var value = JsonElement.ParseValue(ref reader);
        return IsWhole(value) ? value : throw new JsonException(Unreadable);
    }

    /// <summary>Whether every string and name in <paramref name="value"/> can be read.</summary>
    /// <param name="value">A parsed value.</param>
    /// <returns>False when one holds half a surrogate pair or bytes that are not UTF-8.</returns>
    public static bool IsWhole(JsonElement value)
    {
        try
        {
            Read(value);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Whether a string or a name in <paramref name="value"/> holds U+0000, which Postgres keeps in neither <c>text</c> nor <c>jsonb</c>.</summary>
    /// <param name="value">A value that <see cref="IsWhole"/>.</param>
    /// <returns>True when one does.</returns>
    public static bool HoldsNull(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!.Contains('\0', StringComparison.Ordinal),
        JsonValueKind.Array => value.EnumerateArray().Any(HoldsNull),
        JsonValueKind.Object => value.EnumerateObject().Any(p => p.Name.Contains('\0', StringComparison.Ordinal) || HoldsNull(p.Value)),
        _ => false,
    };

    /// <summary>Whether Postgres can keep every number in <paramref name="value"/> in <c>jsonb</c>: its <c>numeric</c> refuses one of more digits.</summary>
    /// <param name="value">A parsed value.</param>
    /// <returns>False when a number has over <see cref="MaxWholeDigits"/> digits before the point or <see cref="MaxFractionDigits"/> after it, its exponent written out.</returns>
    public static bool NumbersFit(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => NumberFits(value.GetRawText()),
        JsonValueKind.Array => value.EnumerateArray().All(NumbersFit),
        JsonValueKind.Object => value.EnumerateObject().All(p => NumbersFit(p.Value)),
        _ => true,
    };

    // A JSON number as Postgres counts it: the exponent moves the point, zeros written after it still count as digits,
    // and an exponent of 2^30 or more is refused even on zero.
    private static bool NumberFits(string number)
    {
        var mark = number.AsSpan().IndexOfAny('e', 'E');
        var exponent = 0;
        if (mark >= 0 && (!int.TryParse(number.AsSpan(mark + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent)
            || Math.Abs((long)exponent) >= 1 << 30))
        {
            return false;
        }

        var digits = (mark < 0 ? number.AsSpan() : number.AsSpan(0, mark)).TrimStart('-');
        var point = digits.IndexOf('.');
        var whole = point < 0 ? digits.Length : point;
        var fraction = point < 0 ? 0 : digits.Length - point - 1;
        if ((long)fraction - exponent > MaxFractionDigits)
        {
            return false;
        }

        var first = digits.IndexOfAnyInRange('1', '9');
        var before = first < whole ? whole - first : whole - first + 1;
        return first < 0 || (long)before + exponent <= MaxWholeDigits;
    }

    // Plain valid UTF-8 with no escape by number always reads, so most bodies skip the walk.
    private static bool MayBeBroken(ReadOnlySpan<byte> json) => json.IndexOf("\\u"u8) >= 0 || !Utf8.IsValid(json);

    private static void Read(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                _ = value.GetString();
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    Read(item);
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    _ = property.Name;
                    Read(property.Value);
                }

                break;
        }
    }
}
