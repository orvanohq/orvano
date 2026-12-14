using System.Globalization;

namespace Orvano.Sdk;

/// <summary>Filter values as the Rows API grammar reads them (spec 0036, AC-14; spec 0073, AC-9).</summary>
internal static class FilterEncoding
{
    /// <summary><paramref name="value"/> double quoted with <c>\</c> and <c>"</c> escaped: always read as text.</summary>
    public static string Quote(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>
    /// One value: a string or an <see cref="IOrvanoValue"/> quoted, an integer as digits, a bool bare, a
    /// <see cref="DateTimeOffset"/> in UTC with six fraction digits, quoted. Anything else throws.
    /// </summary>
    public static string Encode(object? value) => value switch
    {
        string text => Quote(text),
        IOrvanoValue wrapped => Quote(wrapped.Value ?? throw new ArgumentException("An enum value with no string is not a filter value.", nameof(value))),
        bool flag => flag ? "true" : "false",
        long number => number.ToString(CultureInfo.InvariantCulture),
        int number => number.ToString(CultureInfo.InvariantCulture),
        DateTimeOffset moment => Quote(RowJson.EncodeDateTime(moment)),
        null => throw new ArgumentNullException(nameof(value), "null is never a filter value: use IsNull."),
        _ => throw new ArgumentException(
            $"A filter value is a string, a long, an int, a bool, a DateTimeOffset or an enum value, not {value.GetType().Name}; send a decimal as a string.",
            nameof(value)),
    };

    /// <summary>The values of an <c>in</c> condition: one or more, each encoded, in parentheses.</summary>
    public static string EncodeList<T>(IEnumerable<T> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var encoded = values.Select(v => Encode(v)).ToList();
        return encoded.Count == 0
            ? throw new ArgumentException("In needs at least one value: an empty list matches nothing.", nameof(values))
            : "(" + string.Join(',', encoded) + ")";
    }
}
