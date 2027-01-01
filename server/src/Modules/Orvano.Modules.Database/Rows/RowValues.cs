using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Database.Rows;

/// <summary>
/// A column's values between the wire, Npgsql and the event row (spec 0032, AC-3). One representation in memory per
/// kind: text, enum and decimal as <see cref="string"/> (decimal as Postgres's canonical text once read), integer as
/// <see cref="long"/>, boolean as <see cref="bool"/>, datetime as a UTC <see cref="DateTimeOffset"/> (or an
/// <see cref="InfiniteTime"/> read from a row), json as its JSON text, IDs and <c>owner_id</c> as <see cref="Guid"/>.
/// <see langword="null"/> is SQL <c>NULL</c>.
/// </summary>
internal static partial class RowValues
{
    public const int MaxJsonDepth = 32;

    public const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'";

    /// <summary>A value read from a JSON body for a write. <paramref name="code"/> is <c>invalid_type</c> or <c>invalid_value</c>.</summary>
    public static bool TryFromJson(RowColumn column, JsonElement value, out object? parsed, out string code, out string detail)
    {
        parsed = null;
        code = "invalid_type";
        detail = "";
        if (value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        switch (column.Kind)
        {
            case ValueKind.Json:
                if (Depth(value) > MaxJsonDepth)
                {
                    code = "invalid_value";
                    detail = $"A json value nests at most {MaxJsonDepth} levels deep.";
                    return false;
                }

                if (HoldsNul(value))
                {
                    code = "invalid_value";
                    detail = "A json value cannot hold the character \\u0000; Postgres refuses it.";
                    return false;
                }

                parsed = value.GetRawText();
                return true;

            case ValueKind.Boolean:
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    detail = "This column takes true or false.";
                    return false;
                }

                parsed = value.GetBoolean();
                return true;

            case ValueKind.Integer:
                if (value.ValueKind != JsonValueKind.Number)
                {
                    detail = "This column takes a whole number, such as 42.";
                    return false;
                }

                code = "invalid_value";
                return TryInteger(value.GetRawText(), out parsed, out detail);

            case ValueKind.Decimal:
                if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                {
                    detail = "This column takes a decimal as a string, such as \"12.50\".";
                    return false;
                }

                code = "invalid_value";
                return TryDecimal(value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText(), out parsed, out detail);

            default:
                if (value.ValueKind != JsonValueKind.String)
                {
                    detail = column.Kind switch
                    {
                        ValueKind.Datetime => "This column takes a time as an ISO 8601 string, such as \"2026-12-08T10:15:00Z\".",
                        ValueKind.Uuid => "This column takes a UUID string.",
                        ValueKind.Owner => "owner_id takes a user ID (usr_…) or null.",
                        ValueKind.File => "This column takes a file ID (fil_…) or null.",
                        _ => "This column takes a string.",
                    };
                    return false;
                }

                code = "invalid_value";
                return TryFromText(column, value.GetString()!, out parsed, out detail);
        }
    }

    /// <summary>A value read from text: a filter value, or a string from a body or a cursor.</summary>
    public static bool TryFromText(RowColumn column, string text, out object? parsed, out string detail)
    {
        parsed = null;
        detail = "";
        switch (column.Kind)
        {
            case ValueKind.Text:
                if (text.Contains('\0', StringComparison.Ordinal))
                {
                    detail = "A text value cannot hold the character \\u0000; Postgres refuses it.";
                    return false;
                }

                parsed = text;
                return true;

            case ValueKind.Enum:
                if (column.Model.Values is not { } values || !values.Contains(text, StringComparer.Ordinal))
                {
                    detail = $"This column takes one of: {string.Join(", ", column.Model.Values ?? [])}.";
                    return false;
                }

                parsed = text;
                return true;

            case ValueKind.Integer:
                return TryInteger(text, out parsed, out detail);

            case ValueKind.Decimal:
                return TryDecimal(text, out parsed, out detail);

            case ValueKind.Boolean:
                switch (text)
                {
                    case "true":
                        parsed = true;
                        return true;
                    case "false":
                        parsed = false;
                        return true;
                    default:
                        detail = "This column takes true or false.";
                        return false;
                }

            case ValueKind.Datetime:
                if (text.Contains(' ', StringComparison.Ordinal))
                {
                    detail = "A time holds no space. In a query string, send the + of an offset as %2B (2026-12-08T10:15:00%2B01:00), or use Z.";
                    return false;
                }

                if (!TimeText().IsMatch(text)
                    || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                    || time.UtcDateTime.Year is < 1 or > 9999)
                {
                    detail = "A time is ISO 8601 with Z or an offset and at most six fraction digits, years 0001 to 9999, such as 2026-12-08T10:15:00Z.";
                    return false;
                }

                parsed = time.ToUniversalTime();
                return true;

            case ValueKind.Uuid:
                if (!Guid.TryParseExact(text, "D", out var id))
                {
                    detail = "This column takes a UUID, such as 0193f6b2-7c1e-7a3b-9d2e-4f5a6b7c8d9e.";
                    return false;
                }

                parsed = id;
                return true;

            case ValueKind.File:
                if (!OrvanoId.TryParse<FileId>(text, out var file, out _))
                {
                    detail = "This column takes a file ID, such as fil_01jd8x3k9m2n4p5q6r7s8t9v0w.";
                    return false;
                }

                parsed = file.Value;
                return true;

            case ValueKind.Owner:
                if (!OrvanoId.TryParse<UserId>(text, out var user, out _))
                {
                    detail = "owner_id takes a user ID, such as usr_01jd8x3k9m2n4p5q6r7s8t9v0w.";
                    return false;
                }

                parsed = user.Value;
                return true;

            default:
                detail = "A json column cannot be compared with a value.";
                return false;
        }
    }

    /// <summary>A sort key from a cursor, in the wire format <see cref="Key"/> wrote. False for a tampered key.</summary>
    public static bool TryFromCursor(RowColumn column, JsonElement value, out object? parsed)
    {
        parsed = null;
        switch (value.ValueKind)
        {
            case JsonValueKind.Null:
                return !column.IsId;
            case JsonValueKind.True or JsonValueKind.False:
                parsed = value.GetBoolean();
                return column.Kind == ValueKind.Boolean;
            case JsonValueKind.Number:
                if (column.Kind == ValueKind.Integer && value.TryGetInt64(out var number))
                {
                    parsed = number;
                    return true;
                }

                return false;
            case JsonValueKind.String when column.Kind == ValueKind.Datetime && InfiniteTime.Of(value.GetString()!) is { } infinite:
                parsed = infinite;
                return true;
            case JsonValueKind.String:
                return column.Kind is not (ValueKind.Integer or ValueKind.Boolean or ValueKind.Json)
                    && TryFromText(column, value.GetString()!, out parsed, out _);
            default:
                return false;
        }
    }

    /// <summary>The sort key of a value for a cursor: a JSON string, number, boolean or null.</summary>
    public static object? Key(RowColumn column, object? value) => value switch
    {
        null => null,
        DateTimeOffset time => FormatTime(time),
        InfiniteTime infinite => infinite.Text,
        Guid id when column.Kind == ValueKind.Owner => UserId.From(id).ToString(),
        Guid id when column.Kind == ValueKind.File => FileId.From(id).ToString(),
        Guid id => id.ToString("D"),
        _ => value,
    };

    /// <summary>A typed parameter for one value.</summary>
    public static NpgsqlParameter Parameter(RowColumn column, object? value) => new()
    {
        Value = value switch
        {
            null => DBNull.Value,
            _ when column.Kind == ValueKind.Datetime => Microseconds(value),
            _ => value,
        },
        NpgsqlDbType = DbType(column.Kind),
    };

    /// <summary>A typed array parameter for <c>in</c>.</summary>
    public static NpgsqlParameter ArrayParameter(RowColumn column, IReadOnlyList<object> values) => new()
    {
        Value = column.Kind switch
        {
            ValueKind.Integer => values.Cast<long>().ToArray(),
            ValueKind.Boolean => values.Cast<bool>().ToArray(),
            ValueKind.Datetime => values.Select(Microseconds).ToArray(),
            ValueKind.Uuid or ValueKind.Owner or ValueKind.File => values.Cast<Guid>().ToArray(),
            _ => values.Cast<string>().ToArray(),
        },
        NpgsqlDbType = NpgsqlDbType.Array | DbType(column.Kind),
    };

    /// <summary>The placeholder for parameter <paramref name="n"/>: a decimal travels as text and is cast by Postgres.</summary>
    public static string Placeholder(RowColumn column, int n, bool array = false) =>
        column.Kind == ValueKind.Decimal ? (array ? $"${n}::numeric[]" : $"${n}::numeric") : $"${n}";

    /// <summary>How a column is read: decimals and json as Postgres's text, so no digit or key order is lost.</summary>
    public static string ReadExpression(string alias, RowColumn column) =>
        column.Kind is ValueKind.Decimal or ValueKind.Json ? $"{alias}.{column.Quoted}::text" : $"{alias}.{column.Quoted}";

    /// <summary>Reads a column written by <see cref="ReadExpression"/>.</summary>
    public static object? Read(RowColumn column, NpgsqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        return column.Kind switch
        {
            ValueKind.Integer => reader.GetInt64(ordinal),
            ValueKind.Boolean => reader.GetBoolean(ordinal),
            ValueKind.Datetime => ReadTime(reader.GetFieldValue<long>(ordinal)),
            ValueKind.Uuid or ValueKind.Owner or ValueKind.File => reader.GetGuid(ordinal),
            _ => reader.GetString(ordinal),
        };
    }

    /// <summary>Writes a value in the wire format.</summary>
    public static void Write(Utf8JsonWriter writer, RowColumn column, object? value)
    {
        ArgumentNullException.ThrowIfNull(writer);
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case DateTimeOffset time:
                writer.WriteStringValue(FormatTime(time));
                break;
            case InfiniteTime infinite:
                writer.WriteStringValue(FormatTime(infinite.Nearest));
                break;
            case Guid id when column.Kind == ValueKind.Owner:
                writer.WriteStringValue(UserId.From(id).ToString());
                break;
            case Guid id when column.Kind == ValueKind.File:
                writer.WriteStringValue(FileId.From(id).ToString());
                break;
            case Guid id:
                writer.WriteStringValue(id.ToString("D"));
                break;
            case string json when column.Kind == ValueKind.Json:
                writer.WriteRawValue(json, skipInputValidation: false);
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            default:
                throw new InvalidOperationException($"A value of type {value.GetType().Name} reached the column {column.Name}.");
        }
    }

    public static string FormatTime(DateTimeOffset value) => value.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    // A timestamptz travels as Postgres's own number, microseconds from 2000-01-01: as a DateTime, Npgsql would store the
    // first time as -infinity and read both infinities as plain times.
    private static long Microseconds(object value) => value switch
    {
        InfiniteTime infinite => infinite.Microseconds,
        DateTimeOffset time => (time.UtcTicks - PostgresEpoch.Ticks) / TimeSpan.TicksPerMicrosecond,
        _ => throw new InvalidOperationException($"A value of type {value.GetType().Name} reached a datetime column."),
    };

    private static object ReadTime(long microseconds) => microseconds switch
    {
        long.MinValue => InfiniteTime.Past,
        long.MaxValue => InfiniteTime.Future,
        _ => new DateTimeOffset(PostgresEpoch.AddTicks(microseconds * TimeSpan.TicksPerMicrosecond)),
    };

    private static readonly DateTime PostgresEpoch = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static NpgsqlDbType DbType(ValueKind kind) => kind switch
    {
        ValueKind.Integer => NpgsqlDbType.Bigint,
        ValueKind.Boolean => NpgsqlDbType.Boolean,
        ValueKind.Datetime => NpgsqlDbType.TimestampTz,
        ValueKind.Json => NpgsqlDbType.Jsonb,
        ValueKind.Uuid or ValueKind.Owner or ValueKind.File => NpgsqlDbType.Uuid,
        _ => NpgsqlDbType.Text,
    };

    private static bool TryInteger(string text, out object? parsed, out string detail)
    {
        parsed = null;
        detail = "";
        if (!IntegerText().IsMatch(text) || !long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
        {
            detail = "This column takes a whole number within 64 bits, with no fraction or exponent.";
            return false;
        }

        parsed = number;
        return true;
    }

    private static bool TryDecimal(string text, out object? parsed, out string detail)
    {
        parsed = null;
        detail = "";
        if (!DecimalText().IsMatch(text))
        {
            detail = "This column takes a decimal such as \"12.50\" or \"-3\": digits, an optional fraction, no exponent.";
            return false;
        }

        parsed = text;
        return true;
    }

    private static int Depth(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Array => 1 + value.EnumerateArray().Select(Depth).DefaultIfEmpty(0).Max(),
        JsonValueKind.Object => 1 + value.EnumerateObject().Select(p => Depth(p.Value)).DefaultIfEmpty(0).Max(),
        _ => 0,
    };

    private static bool HoldsNul(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!.Contains('\0', StringComparison.Ordinal),
        JsonValueKind.Array => value.EnumerateArray().Any(HoldsNul),
        JsonValueKind.Object => value.EnumerateObject().Any(p => p.Name.Contains('\0', StringComparison.Ordinal) || HoldsNul(p.Value)),
        _ => false,
    };

    [GeneratedRegex("^-?(0|[1-9][0-9]*)\\z", RegexOptions.CultureInvariant)]
    private static partial Regex IntegerText();

    [GeneratedRegex("^-?[0-9]{1,1000}(\\.[0-9]{1,1000})?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex DecimalText();

    [GeneratedRegex("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}(:[0-9]{2}(\\.[0-9]{1,6})?)?(Z|[+-][0-9]{2}:[0-9]{2})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TimeText();
}

/// <summary>
/// A <c>timestamptz</c> that is no time: <c>-infinity</c>, which an earlier version stored for <c>0001-01-01T00:00:00Z</c>,
/// and <c>infinity</c>. It is answered as the first or last time the API knows, so a filter on that time finds it too; a
/// cursor keeps it apart, since Postgres sorts it before or after that time.
/// </summary>
internal sealed record InfiniteTime(string Text, long Microseconds, DateTimeOffset Nearest)
{
    public static readonly InfiniteTime Past = new("-infinity", long.MinValue, DateTimeOffset.MinValue);

    public static readonly InfiniteTime Future = new("infinity", long.MaxValue, DateTimeOffset.MaxValue.AddTicks(-(TimeSpan.TicksPerMicrosecond - 1)));

    public static InfiniteTime? Of(string text) => text == Past.Text ? Past : text == Future.Text ? Future : null;

    /// <summary>The infinite time answered as <paramref name="value"/>, or null for any other value.</summary>
    public static InfiniteTime? Beside(object? value) => value is not DateTimeOffset time ? null : time == Past.Nearest ? Past : time == Future.Nearest ? Future : null;
}
