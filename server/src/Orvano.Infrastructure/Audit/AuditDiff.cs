using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Wire.Json;

namespace Orvano.Infrastructure.Audit;

/// <summary>
/// The one builder of an audit row's <c>diff</c> (spec 0014, "Diff builder"): <c>{"before": {...} | null, "after":
/// {...} | null}</c>, always with both keys, which is the shape the check <c>ck_audit_events_diff</c> demands. Every
/// module builds its diffs here.
/// </summary>
public static class AuditDiff
{
    /// <summary>
    /// Builds the diff from the changed fields before and after the change; <see langword="null"/> for a side means the
    /// thing did not exist on that side (created or removed).
    /// </summary>
    /// <param name="before">The fields before, by their snake_case name, or <see langword="null"/>.</param>
    /// <param name="after">The fields after, by their snake_case name, or <see langword="null"/>.</param>
    /// <returns>The diff as a JSON object.</returns>
    /// <exception cref="ArgumentException">
    /// A value is not <see langword="null"/>, a <see cref="string"/>, an <see cref="int"/>, a <see cref="long"/>, a
    /// <see cref="bool"/>, a <see cref="DateTimeOffset"/> (written in UTC with six fraction digits), a list of strings
    /// or a <see cref="JsonNode"/> (written as it is).
    /// </exception>
    public static JsonElement Of(IReadOnlyList<(string Name, object? Value)>? before, IReadOnlyList<(string Name, object? Value)>? after)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            Write(writer, "before", before);
            Write(writer, "after", after);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }

    private static void Write(Utf8JsonWriter writer, string name, IReadOnlyList<(string Name, object? Value)>? fields)
    {
        if (fields is null)
        {
            writer.WriteNull(name);
            return;
        }

        writer.WriteStartObject(name);
        foreach (var (field, value) in fields)
        {
            switch (value)
            {
                case null:
                    writer.WriteNull(field);
                    break;
                case string text:
                    writer.WriteString(field, text);
                    break;
                case int number:
                    writer.WriteNumber(field, number);
                    break;
                case long number:
                    writer.WriteNumber(field, number);
                    break;
                case bool flag:
                    writer.WriteBoolean(field, flag);
                    break;
                case DateTimeOffset time:
                    writer.WriteString(field, time.UtcDateTime.ToString(UtcTimestampConverter.Format, CultureInfo.InvariantCulture));
                    break;
                case JsonNode node:
                    writer.WritePropertyName(field);
                    node.WriteTo(writer);
                    break;
                case IEnumerable<string> list:
                    writer.WriteStartArray(field);
                    foreach (var item in list)
                    {
                        writer.WriteStringValue(item);
                    }

                    writer.WriteEndArray();
                    break;
                default:
                    throw new ArgumentException($"The audit diff field '{field}' has a value of type {value.GetType().Name}; use a string, number, bool, time, string list or JsonNode.", name);
            }
        }

        writer.WriteEndObject();
    }
}
