using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orvano.Modules.Database.Changes;

namespace Orvano.Modules.Database.Schema;

/// <summary>The wire names of column types and <c>on_delete</c> choices, and the Postgres type of each column type.</summary>
internal static class ColumnTypes
{
    /// <summary>The types an operation may ask for (<c>uuid</c> is for system columns only).</summary>
    public static IReadOnlyList<string> Names { get; } = ["text", "integer", "decimal", "boolean", "datetime", "json", "enum", "file", "relation"];

    public static IReadOnlyList<string> OnDeleteNames { get; } = ["restrict", "cascade", "set_null"];

    public static bool TryParse(string? name, out ColumnType type)
    {
        (var found, type) = name switch
        {
            "text" => (true, ColumnType.Text),
            "integer" => (true, ColumnType.Integer),
            "decimal" => (true, ColumnType.Decimal),
            "boolean" => (true, ColumnType.Boolean),
            "datetime" => (true, ColumnType.Datetime),
            "json" => (true, ColumnType.Json),
            "enum" => (true, ColumnType.Enum),
            "file" => (true, ColumnType.File),
            "relation" => (true, ColumnType.Relation),
            _ => (false, default),
        };
        return found;
    }

    public static IReadOnlyList<string> OnRowDeleteNames { get; } = ["keep", "delete"];

    public static bool TryParseOnRowDelete(string? name, out OnRowDelete onRowDelete)
    {
        (var found, onRowDelete) = name switch
        {
            "keep" => (true, OnRowDelete.Keep),
            "delete" => (true, OnRowDelete.Delete),
            _ => (false, default),
        };
        return found;
    }

    public static string ToName(this OnRowDelete onRowDelete) => onRowDelete switch
    {
        OnRowDelete.Keep => "keep",
        OnRowDelete.Delete => "delete",
        _ => throw new ArgumentOutOfRangeException(nameof(onRowDelete), onRowDelete, "Unknown on_row_delete."),
    };

    public static bool TryParseOnDelete(string? name, out OnDelete onDelete)
    {
        (var found, onDelete) = name switch
        {
            "restrict" => (true, OnDelete.Restrict),
            "cascade" => (true, OnDelete.Cascade),
            "set_null" => (true, OnDelete.SetNull),
            _ => (false, default),
        };
        return found;
    }

    public static string ToName(this OnDelete onDelete) => onDelete switch
    {
        OnDelete.Restrict => "restrict",
        OnDelete.Cascade => "cascade",
        OnDelete.SetNull => "set_null",
        _ => throw new ArgumentOutOfRangeException(nameof(onDelete), onDelete, "Unknown on_delete."),
    };

    public static string ToName(this ColumnType type) => type switch
    {
        ColumnType.Text => "text",
        ColumnType.Integer => "integer",
        ColumnType.Decimal => "decimal",
        ColumnType.Boolean => "boolean",
        ColumnType.Datetime => "datetime",
        ColumnType.Json => "json",
        ColumnType.Enum => "enum",
        ColumnType.File => "file",
        ColumnType.Relation => "relation",
        ColumnType.Uuid => "uuid",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown column type."),
    };

    /// <summary>The Postgres type a column of this type is stored as (spec 0028, AC-4).</summary>
    public static string SqlType(ColumnType type) => type switch
    {
        ColumnType.Text or ColumnType.Enum => "text",
        ColumnType.Integer => "bigint",
        ColumnType.Decimal => "numeric",
        ColumnType.Boolean => "boolean",
        ColumnType.Datetime => "timestamptz",
        ColumnType.Json => "jsonb",
        ColumnType.File or ColumnType.Relation or ColumnType.Uuid => "uuid",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown column type."),
    };

    /// <summary>The SQL of <c>ON DELETE</c>.</summary>
    public static string SqlOnDelete(OnDelete onDelete) => onDelete switch
    {
        OnDelete.Restrict => "RESTRICT",
        OnDelete.Cascade => "CASCADE",
        OnDelete.SetNull => "SET NULL",
        _ => throw new ArgumentOutOfRangeException(nameof(onDelete), onDelete, "Unknown on_delete."),
    };
}

/// <summary>
/// Defaults (spec 0028, "Operations", shape rules): parsing a default sent as JSON into the stored canonical JSON of its
/// type, and rendering that as a SQL literal through <see cref="SqlText"/>.
/// </summary>
internal static partial class DefaultValues
{
    public const int MaxText = 1_000;
    public const int MaxJson = 10_000;

    // What Postgres's numeric holds, which jsonb keeps its numbers in.
    private const int MaxWholeDigits = 131_072;
    private const int MaxFractionDigits = 16_383;

    /// <summary>The datetime default meaning the transaction's time.</summary>
    public const string Now = "now";

    /// <summary>
    /// Parses <paramref name="value"/> as a default of <paramref name="type"/>. On success <paramref name="canonical"/> is
    /// the JSON stored and shown; on failure <paramref name="code"/> and <paramref name="detail"/> say why.
    /// </summary>
    public static bool TryParse(ColumnType type, JsonElement value, out JsonElement canonical, out string code, out string detail)
    {
        canonical = default;
        code = "invalid_value";
        detail = "";
        if (!JsonText.IsWhole(value))
        {
            detail = "A default holds no \\u escape of half a surrogate pair.";
            return false;
        }

        switch (type)
        {
            case ColumnType.Text or ColumnType.Enum:
                if (value.ValueKind != JsonValueKind.String)
                {
                    detail = "A text or enum default is a JSON string.";
                    return false;
                }

                var text = value.GetString()!;
                if (text.Length > MaxText)
                {
                    code = "too_long";
                    detail = $"A text default is at most {MaxText} characters.";
                    return false;
                }

                if (text.Any(c => char.IsControl(c) && c is not ('\t' or '\n')))
                {
                    detail = "A text default holds no control character other than tab and newline.";
                    return false;
                }

                canonical = JsonSerializer.SerializeToElement(text);
                return true;

            case ColumnType.Integer:
                var raw = value.ValueKind == JsonValueKind.Number ? value.GetRawText() : "";
                if (!IntegerToken().IsMatch(raw) || !value.TryGetInt64(out var integer))
                {
                    detail = "An integer default is a JSON whole number within 64 bits, such as 0 or -12.";
                    return false;
                }

                canonical = JsonSerializer.SerializeToElement(integer);
                return true;

            case ColumnType.Decimal:
                if (value.ValueKind != JsonValueKind.String || !DecimalText().IsMatch(value.GetString()!))
                {
                    detail = "A decimal default is a JSON string of digits, such as \"12.50\" or \"-3\".";
                    return false;
                }

                canonical = JsonSerializer.SerializeToElement(value.GetString());
                return true;

            case ColumnType.Boolean:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    detail = "A boolean default is true or false.";
                    return false;
                }

                canonical = JsonSerializer.SerializeToElement(value.GetBoolean());
                return true;

            case ColumnType.Datetime:
                if (value.ValueKind != JsonValueKind.String)
                {
                    detail = "A datetime default is \"now\" or an ISO 8601 time with an offset, such as \"2026-01-01T00:00:00Z\".";
                    return false;
                }

                var when = value.GetString()!;
                if (when == Now)
                {
                    canonical = JsonSerializer.SerializeToElement(Now);
                    return true;
                }

                if (!TimeText().IsMatch(when)
                    || !DateTimeOffset.TryParse(when, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                {
                    detail = "A datetime default is \"now\" or an ISO 8601 time with an offset, such as \"2026-01-01T00:00:00Z\".";
                    return false;
                }

                canonical = JsonSerializer.SerializeToElement(FormatTime(parsed));
                return true;

            case ColumnType.Json:
                if (value.ValueKind == JsonValueKind.Null)
                {
                    detail = "A json default cannot be JSON null; leave the default out instead.";
                    return false;
                }

                if (HoldsNul(value))
                {
                    detail = "A json default cannot hold the character \\u0000; Postgres refuses it.";
                    return false;
                }

                if (!NumbersFit(value))
                {
                    detail = $"A number in a json default has at most {MaxWholeDigits} digits before the point and {MaxFractionDigits} after; Postgres refuses more.";
                    return false;
                }

                var json = JsonSerializer.Serialize(value);
                if (json.Length > MaxJson)
                {
                    code = "too_long";
                    detail = $"A json default is at most {MaxJson} characters written out.";
                    return false;
                }

                using (var document = JsonDocument.Parse(json))
                {
                    canonical = document.RootElement.Clone();
                }

                return true;

            default:
                detail = "File and relation columns take no default.";
                return false;
        }
    }

    /// <summary>The SQL literal of a canonical default (spec 0028, AC-16): rendered by type from the parsed value.</summary>
    public static string Literal(ColumnType type, JsonElement canonical) => type switch
    {
        ColumnType.Text or ColumnType.Enum => SqlText.TextLiteral(canonical.GetString()!) + "::text",
        ColumnType.Integer => SqlText.IntegerLiteral(canonical.GetInt64()),
        ColumnType.Decimal => SqlText.DecimalLiteral(Checked(canonical.GetString()!)),
        ColumnType.Boolean => SqlText.BooleanLiteral(canonical.GetBoolean()),
        ColumnType.Datetime when canonical.GetString() == Now => "now()",
        ColumnType.Datetime => SqlText.TimeLiteral(DateTimeOffset.Parse(canonical.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.None)),
        ColumnType.Json => SqlText.JsonLiteral(JsonSerializer.Serialize(canonical)),
        _ => throw new InvalidOperationException($"A {type.ToName()} column has no default."),
    };

    public static string FormatTime(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

    private static string Checked(string digits) =>
        DecimalText().IsMatch(digits) ? digits : throw new InvalidOperationException("A decimal default reached SQL without passing the decimal rule.");

    private static bool HoldsNul(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString()!.Contains('\0', StringComparison.Ordinal);
            case JsonValueKind.Array:
                return value.EnumerateArray().Any(HoldsNul);
            case JsonValueKind.Object:
                return value.EnumerateObject().Any(p => p.Name.Contains('\0', StringComparison.Ordinal) || HoldsNul(p.Value));
            default:
                return false;
        }
    }

    private static bool NumbersFit(JsonElement value) => value.ValueKind switch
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

    [GeneratedRegex("^-?(0|[1-9][0-9]*)\\z", RegexOptions.CultureInvariant)]
    private static partial Regex IntegerToken();

    [GeneratedRegex("^-?[0-9]{1,1000}(\\.[0-9]{1,1000})?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DecimalText();

    [GeneratedRegex("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}(:[0-9]{2}(\\.[0-9]{1,7})?)?(Z|[+-][0-9]{2}:[0-9]{2})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TimeText();
}
