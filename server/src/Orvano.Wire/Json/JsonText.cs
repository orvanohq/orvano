using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

namespace Orvano.Wire.Json;

/// <summary>
/// Parses JSON that comes from outside and refuses text nobody can read. The parser takes a <c>\u</c> escape of half a
/// surrogate pair, and bytes that are not UTF-8 inside a string, and only reading that string or name fails, with an
/// <see cref="InvalidOperationException"/> far from the parse. Here both are a <see cref="JsonException"/> at the parse,
/// so the place that refuses bad JSON refuses them too. <see cref="HoldsNull"/>, <see cref="NumbersFit"/> and
/// <see cref="WrittenFits"/> find what is JSON but is not stored as sent.
/// </summary>
public static class JsonText
{
    /// <summary>The most digits of a number in stored JSON, before and after the point together, its exponent written out.</summary>
    public const int MaxNumberDigits = 1_000;

    /// <summary>How many times its own limit a body or a value may take once every number in it is written out.</summary>
    public const int MaxWrittenGrowth = 4;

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

    /// <summary>
    /// Whether every number in <paramref name="value"/> has at most <see cref="MaxNumberDigits"/> digits once its exponent is
    /// written out, as <c>jsonb</c> answers it. Every double fits, and Postgres holds every number that does.
    /// </summary>
    /// <param name="value">A parsed value.</param>
    /// <returns>False when one is longer.</returns>
    public static bool NumbersFit(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number => Digits(JsonMarshal.GetRawUtf8Value(value), out _) <= MaxNumberDigits,
        JsonValueKind.Array => value.EnumerateArray().All(NumbersFit),
        JsonValueKind.Object => value.EnumerateObject().All(p => NumbersFit(p.Value)),
        _ => true,
    };

    /// <summary>
    /// Whether <paramref name="value"/>, with every number's exponent written out, takes at most
    /// <see cref="MaxWrittenGrowth"/> times <paramref name="maxBytes"/>, so what is read stays in proportion to the limit on
    /// what is sent (<see cref="WrittenLength"/>).
    /// </summary>
    /// <param name="value">A parsed value.</param>
    /// <param name="maxBytes">The limit on the value as sent, in bytes.</param>
    /// <returns>False when it takes more.</returns>
    public static bool WrittenFits(JsonElement value, long maxBytes) =>
        WrittenLength(JsonMarshal.GetRawUtf8Value(value), maxBytes * MaxWrittenGrowth) <= maxBytes * MaxWrittenGrowth;

    /// <summary>
    /// The length of <paramref name="json"/> with every number's exponent written out, never less than as sent. A number that
    /// is too long for <see cref="NumbersFit"/> counts as the longest that is not.
    /// </summary>
    /// <param name="json">One valid JSON value as UTF-8.</param>
    /// <param name="stopAfter">The counting stops at the first length past this.</param>
    /// <returns>The length in bytes, or one past <paramref name="stopAfter"/>.</returns>
    public static long WrittenLength(ReadOnlySpan<byte> json, long stopAfter = long.MaxValue)
    {
        long length = json.Length;
        if (length > stopAfter || !MayHoldExponent(json))
        {
            return length;
        }

        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = int.MaxValue });
        while (length <= stopAfter && reader.Read())
        {
            if (reader.TokenType == JsonTokenType.Number)
            {
                var number = reader.ValueSpan;
                var written = Math.Min(Digits(number, out var point), MaxNumberDigits) + (number[0] == '-' ? 1 : 0) + (point ? 1 : 0);
                length += Math.Max(0, written - number.Length);
            }
        }

        return length;
    }

    // The digits Postgres would write, counted and never built: the exponent moves the point, zeros written after it stay,
    // and a zero has one digit before it. An exponent of 2^30 or more is too long even on zero, as it is for Postgres.
    private static long Digits(ReadOnlySpan<byte> number, out bool point)
    {
        var mark = number.IndexOfAny((byte)'e', (byte)'E');
        var exponent = 0;
        point = false;
        if (mark >= 0 && (!int.TryParse(number[(mark + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent)
            || Math.Abs((long)exponent) >= 1 << 30))
        {
            return long.MaxValue;
        }

        var digits = (mark < 0 ? number : number[..mark]).TrimStart((byte)'-');
        var dot = digits.IndexOf((byte)'.');
        var whole = dot < 0 ? digits.Length : dot;
        var fraction = dot < 0 ? 0 : digits.Length - dot - 1;
        var first = digits.IndexOfAnyInRange((byte)'1', (byte)'9');
        var before = first < whole ? whole - first : whole - first + 1;
        var after = Math.Max(0, (long)fraction - exponent);
        point = after > 0;
        return (first < 0 ? 1 : Math.Max(1, (long)before + exponent)) + after;
    }

    // Only a digit followed by e or E can be an exponent, so most JSON skips the walk.
    private static bool MayHoldExponent(ReadOnlySpan<byte> json)
    {
        for (var rest = json; rest.IndexOfAny((byte)'e', (byte)'E') is >= 0 and var mark; rest = rest[(mark + 1)..])
        {
            if (mark > 0 && char.IsAsciiDigit((char)rest[mark - 1]))
            {
                return true;
            }
        }

        return false;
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
