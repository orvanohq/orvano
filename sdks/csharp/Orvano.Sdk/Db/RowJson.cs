using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orvano.Sdk;

/// <summary>
/// The helpers the file <c>orvano types --lang cs</c> writes calls (spec 0073, AC-12): reading a row's JSON with a
/// <see cref="FormatException"/> naming the table and column, and writing values in the API's form. They read
/// <see cref="JsonObject"/> by hand, so the types file needs no source generator and stays safe for Native AOT.
/// </summary>
public static class RowJson
{
    /// <summary>A required text like value.</summary>
    /// <param name="json">The row.</param>
    /// <param name="table">The table, for the error.</param>
    /// <param name="column">The column.</param>
    public static string Text(JsonObject json, string table, string column) =>
        TextOf(Get(json, column)) ?? throw Bad(table, column, "a string", Get(json, column));

    /// <summary>A nullable text like value; a missing key reads as null.</summary>
    /// <inheritdoc cref="Text(JsonObject, string, string)" />
    public static string? TextOrNull(JsonObject json, string table, string column) =>
        Get(json, column) is { } node ? TextOf(node) ?? throw Bad(table, column, "a string or null", node) : null;

    /// <summary>A required integer.</summary>
    /// <inheritdoc cref="Text(JsonObject, string, string)" />
    public static long Number(JsonObject json, string table, string column) =>
        IntegerOf(Get(json, column)) ?? throw Bad(table, column, "an integer", Get(json, column));

    /// <summary>A nullable integer; a missing key reads as null.</summary>
    /// <inheritdoc cref="Text(JsonObject, string, string)" />
    public static long? NumberOrNull(JsonObject json, string table, string column) =>
        Get(json, column) is { } node ? IntegerOf(node) ?? throw Bad(table, column, "an integer or null", node) : null;

    /// <summary>A required boolean.</summary>
    /// <inheritdoc cref="Text(JsonObject, string, string)" />
    public static bool Boolean(JsonObject json, string table, string column) =>
        BooleanOf(Get(json, column)) ?? throw Bad(table, column, "a boolean", Get(json, column));

    /// <summary>A nullable boolean; a missing key reads as null.</summary>
    /// <inheritdoc cref="Text(JsonObject, string, string)" />
    public static bool? BooleanOrNull(JsonObject json, string table, string column) =>
        Get(json, column) is { } node ? BooleanOf(node) ?? throw Bad(table, column, "a boolean or null", node) : null;

    /// <summary>A required date and time, in UTC.</summary>
    /// <inheritdoc cref="Text(JsonObject, string, string)" />
    public static DateTimeOffset DateTime(JsonObject json, string table, string column) =>
        ParseDateTime(TextOf(Get(json, column))) ?? throw Bad(table, column, "a date and time", Get(json, column));

    /// <summary>A nullable date and time, in UTC; a missing key reads as null.</summary>
    /// <inheritdoc cref="Text(JsonObject, string, string)" />
    public static DateTimeOffset? DateTimeOrNull(JsonObject json, string table, string column) =>
        Get(json, column) is null ? null : DateTime(json, table, column);

    /// <summary>A <c>json</c> column's value, a copy detached from the row: any JSON, or null.</summary>
    /// <inheritdoc cref="Text(JsonObject, string, string)" />
    public static JsonNode? Value(JsonObject json, string table, string column) => Get(json, column)?.DeepClone();

    /// <summary>A required enum value.</summary>
    /// <typeparam name="T">The enum struct.</typeparam>
    /// <inheritdoc cref="Text(JsonObject, string, string)" />
    public static T Enum<T>(JsonObject json, string table, string column)
        where T : struct, IOrvanoEnumValue<T> => T.From(Text(json, table, column));

    /// <summary>A nullable enum value; a missing key reads as null.</summary>
    /// <typeparam name="T">The enum struct.</typeparam>
    /// <inheritdoc cref="Text(JsonObject, string, string)" />
    public static T? EnumOrNull<T>(JsonObject json, string table, string column)
        where T : struct, IOrvanoEnumValue<T> => TextOrNull(json, table, column) is { } text ? T.From(text) : null;

    /// <summary>A required <c>file</c> column's link (spec 0051).</summary>
    /// <inheritdoc cref="Text(JsonObject, string, string)" />
    public static OrvanoFileLink FileLink(JsonObject json, string table, string column)
    {
        var node = Get(json, column);
        if (node is not JsonObject link)
        {
            throw Bad(table, column, "a file link", node);
        }

        try
        {
            return OrvanoFileLink.FromJson(link);
        }
        catch (FormatException error)
        {
            throw new FormatException($"{table}.{column}: {error.Message}", error);
        }
    }

    /// <summary>A nullable <c>file</c> column's link; a missing key reads as null.</summary>
    /// <inheritdoc cref="Text(JsonObject, string, string)" />
    public static OrvanoFileLink? FileLinkOrNull(JsonObject json, string table, string column) =>
        Get(json, column) is null ? null : FileLink(json, table, column);

    /// <summary>An expanded row under <paramref name="key"/>, read with <paramref name="decode"/>, or null when the query did not expand it.</summary>
    /// <typeparam name="T">The related row.</typeparam>
    /// <param name="json">The row.</param>
    /// <param name="key">The key the related row is answered under.</param>
    /// <param name="decode">Reads the related row.</param>
    public static T? RowOrNull<T>(JsonObject json, string key, Func<JsonObject, T> decode)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(decode);
        return Get(json, key) switch
        {
            null => null,
            JsonObject row => decode(row),
            var other => throw new FormatException($"{key}: expected a related row or null, got {KindOf(other)}."),
        };
    }

    /// <summary><paramref name="value"/> in UTC as <c>yyyy-MM-ddTHH:mm:ss.ffffffZ</c>, the form the API answers.</summary>
    /// <param name="value">The moment.</param>
    public static string EncodeDateTime(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

    /// <summary>A required column's value to write; null throws <see cref="ArgumentException"/> naming the column.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="value">The value.</param>
    /// <param name="table">The table, for the error.</param>
    /// <param name="column">The column.</param>
    public static T Required<T>(T? value, string table, string column)
        where T : class => value ?? throw new ArgumentException($"{table}.{column} is required, so it cannot be null.", column);

    /// <summary>A required column's value to write; null throws <see cref="ArgumentException"/> naming the column.</summary>
    /// <inheritdoc cref="Required{T}(T, string, string)" />
    public static T RequiredValue<T>(T? value, string table, string column)
        where T : struct => value ?? throw new ArgumentException($"{table}.{column} is required, so it cannot be null.", column);

    internal static string? TextOf(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    internal static DateTimeOffset? ParseDateTime(string? text) =>
        text is not null && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUniversalTime()
            : null;

    private static long? IntegerOf(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.Number
        && long.TryParse(value.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;

    private static bool? BooleanOf(JsonNode? node) =>
        node is JsonValue value ? value.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        } : null;

    private static JsonNode? Get(JsonObject json, string column)
    {
        ArgumentNullException.ThrowIfNull(json);
        return json.TryGetPropertyValue(column, out var node) ? node : null;
    }

    private static string KindOf(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject => "an object",
        JsonArray => "a list",
        _ => node.GetValueKind() switch
        {
            JsonValueKind.String => "a string",
            JsonValueKind.Number => "a number",
            JsonValueKind.True or JsonValueKind.False => "a boolean",
            _ => "a value",
        },
    };

    private static FormatException Bad(string table, string column, string expected, JsonNode? got) =>
        new($"{table}.{column}: expected {expected}, got {KindOf(got)}.");
}
