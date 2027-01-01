using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orvano.Cli.Core.Operations;

/// <summary>
/// Prints a generated command's answer (spec 0070, AC-9, AC-10, AC-13): with <c>--json</c> the server's own text, in
/// text a table for a list and <c>name: value</c> lines for an object.
/// </summary>
internal sealed class OperationOutput(CliContext context, OperationSpec spec)
{
    private static JsonSerializerOptions Relaxed => Output.Relaxed;

    private TextWriter Out => context.Host.Out;

    /// <summary>One answer: a page, an object, a dry run envelope or an empty answer.</summary>
    public void Print(RawAnswer answer, bool dryRun, bool paged)
    {
        var empty = string.IsNullOrWhiteSpace(answer.Text);
        if (context.Json)
        {
            Out.WriteLine(empty ? $"{{\"status\":{answer.Status.ToString(CultureInfo.InvariantCulture)}}}" : answer.Text.Trim());
            Out.Flush();
            return;
        }

        if (empty)
        {
            Out.WriteLine("Done.");
            Out.Flush();
            return;
        }

        var node = Parse(answer);
        if (dryRun && node is JsonObject envelope && envelope["dry_run"] is not null)
        {
            var result = envelope["result"];
            if (result is null)
            {
                var status = envelope["status"]?.ToJsonString() ?? answer.Status.ToString(CultureInfo.InvariantCulture);
                Out.WriteLine($"Dry run: nothing changed. The server would answer {status}.");
            }
            else
            {
                Out.WriteLine("Dry run: nothing changed.");
                Value(result);
            }

            Out.Flush();
            return;
        }

        Value(node);
        if (paged && node is JsonObject page && page["next_cursor"] is JsonValue next && next.TryGetValue<string>(out var cursor))
        {
            context.Output.Notice($"More results: run it again with --cursor {cursor}, or with --all.");
        }

        Out.Flush();
    }

    /// <summary>Every page of <c>--all</c> (AC-10).</summary>
    public void All(JsonArray items)
    {
        if (context.Json)
        {
            var all = new JsonObject { ["data"] = items, ["next_cursor"] = null };
            Out.WriteLine(all.ToJsonString(Relaxed));
        }
        else
        {
            Table(items);
        }

        Out.Flush();
    }

    /// <summary>The answer text as JSON; text that is not JSON is <c>cli.unexpected</c>.</summary>
    public static JsonObject ParseObject(RawAnswer answer, string baseUrl)
    {
        try
        {
            return JsonNode.Parse(answer.Text) as JsonObject
                ?? throw CliErrors.Unexpected($"The answer from {baseUrl} is not a JSON object.", answer.Status);
        }
        catch (JsonException)
        {
            throw CliErrors.Unexpected($"The answer from {baseUrl} is not JSON (HTTP {answer.Status}).", answer.Status);
        }
    }

    private static JsonNode? Parse(RawAnswer answer)
    {
        try
        {
            return JsonNode.Parse(answer.Text);
        }
        catch (JsonException)
        {
            throw CliErrors.Unexpected($"The answer is not JSON (HTTP {answer.Status}).", answer.Status);
        }
    }

    private void Value(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject list when list["data"] is JsonArray rows && rows.All(r => r is JsonObject):
                Table(rows);

                // What the answer says beside its list, such as whether any delivery reached the server.
                Lines(list.Where(p => p.Key is not ("data" or "next_cursor")));
                break;
            case JsonObject item:
                Lines(item);
                break;
            case JsonArray rows when rows.All(r => r is JsonObject):
                Table(rows);
                break;
            default:
                Out.WriteLine(Cell(node));
                break;
        }
    }

    /// <summary>A tab separated table with an upper case header (AC-13).</summary>
    private void Table(JsonArray rows)
    {
        if (rows.Count == 0)
        {
            Out.WriteLine("Nothing here yet.");
            return;
        }

        var columns = spec.Columns.Count > 0 ? spec.Columns : DefaultColumns(rows);
        Out.WriteLine(string.Join('\t', columns.Select(c => c.ToUpperInvariant().Replace('_', ' '))));
        foreach (var row in rows.OfType<JsonObject>())
        {
            Out.WriteLine(string.Join('\t', columns.Select(c => Cell(row[c]))));
        }
    }

    /// <summary>When the contract gave no columns: <c>id</c>, then the first row's scalars, at most six.</summary>
    private static List<string> DefaultColumns(JsonArray rows)
    {
        var first = (JsonObject)rows[0]!;
        var columns = new List<string>();
        if (first.ContainsKey("id"))
        {
            columns.Add("id");
        }

        foreach (var (name, value) in first)
        {
            if (columns.Count == 6)
            {
                break;
            }

            if (name != "id" && value is null or JsonValue)
            {
                columns.Add(name);
            }
        }

        return columns;
    }

    /// <summary><c>name: value</c> lines: scalars, one level of nesting, lists joined or counted (AC-13).</summary>
    private void Lines(IEnumerable<KeyValuePair<string, JsonNode?>> item)
    {
        foreach (var (name, value) in item)
        {
            if (value is JsonObject child)
            {
                if (child.Count == 0)
                {
                    Out.WriteLine($"{name}: -");
                }

                foreach (var (childName, childValue) in child)
                {
                    Out.WriteLine($"{name}.{childName}: {Cell(childValue)}");
                }
            }
            else
            {
                Out.WriteLine($"{name}: {Cell(value)}");
            }
        }
    }

    /// <summary>One value on one line: <c>-</c> for null, <c>yes</c> or <c>no</c>, lists joined or counted, deeper values as compact JSON.</summary>
    private static string Cell(JsonNode? node)
    {
        var text = node switch
        {
            null => "-",
            JsonValue value when value.GetValueKind() == JsonValueKind.True => "yes",
            JsonValue value when value.GetValueKind() == JsonValueKind.False => "no",
            JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
            JsonArray list when list.Count == 0 => "-",
            JsonArray list when list.All(i => i is JsonValue) => string.Join(", ", list.Select(Cell)),
            JsonArray list when list.All(i => i is JsonObject) => $"{list.Count} items",
            _ => node.ToJsonString(Relaxed),
        };
        return text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
    }
}
