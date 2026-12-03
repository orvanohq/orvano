using System.Text.Json;

namespace Orvano.Modules.Projects.Domain;

/// <summary>Builds an audit row's <c>diff</c>: <c>{"before": {...} | null, "after": {...} | null}</c>, with string, number, null, string list and UTC time values.</summary>
internal static class AuditDiff
{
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
                case DateTimeOffset time:
                    writer.WriteString(field, time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case IEnumerable<string> list:
                    writer.WriteStartArray(field);
                    foreach (var item in list)
                    {
                        writer.WriteStringValue(item);
                    }

                    writer.WriteEndArray();
                    break;
                case int number:
                    writer.WriteNumber(field, number);
                    break;
                case long number:
                    writer.WriteNumber(field, number);
                    break;
                default:
                    writer.WriteString(field, Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture));
                    break;
            }
        }

        writer.WriteEndObject();
    }
}
