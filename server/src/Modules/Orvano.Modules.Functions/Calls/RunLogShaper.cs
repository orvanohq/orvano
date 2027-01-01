using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Orvano.Infrastructure.Redaction;
using Orvano.Wire.Json;
using Orvano.Wire.Sandbox;

namespace Orvano.Modules.Functions.Calls;

/// <summary>A run's log, shaped: the JSON array stored in <c>functions.runs.logs</c> and the lines it dropped.</summary>
internal sealed record ShapedLogs(string Json, int Dropped);

/// <summary>
/// Turns a call's captured lines into run log entries (spec 0062, AC-13): redact first, in the raw line, every opened secret
/// value of at least 8 bytes, the function key and the user token, also in their JSON escaped forms; then read a JSON object
/// line with a string <c>message</c> or <c>msg</c> as a structured line; then keep at most <c>Functions:RunHistory:MaxLogBytes</c>.
/// Postgres answers a number with its exponent written out, so when that takes a line's fields or the whole log past
/// <see cref="JsonText.MaxWrittenGrowth"/> times its limit, the numbers that grow most are kept as strings. Pure.
/// </summary>
internal static class RunLogShaper
{
    public const int MinSecretBytes = 8;
    public const int MaxJsonLineBytes = 8 * 1024;
    public const int MaxFieldsBytes = 4 * 1024;

    // Deeper than this a line stays text: the row, the log stream and an answer each wrap the fields in levels of their own.
    private static readonly JsonDocumentOptions Nesting = new() { MaxDepth = 32 };

    private static readonly JavaScriptEncoder Relaxed = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

    public static ShapedLogs Shape(IReadOnlyList<SandboxLogLine>? lines, int executorDropped, IEnumerable<string> secretValues, string key, string? userToken,
        int maxBytes)
    {
        var needles = Needles(secretValues, key, userToken);
        var (logs, written) = Shape(lines, executorDropped, needles, maxBytes, growing: true);
        return written <= (long)maxBytes * JsonText.MaxWrittenGrowth ? logs : Shape(lines, executorDropped, needles, maxBytes, growing: false).Logs;
    }

    // The log, and its messages and fields' length as Postgres answers them.
    private static (ShapedLogs Logs, long Written) Shape(IReadOnlyList<SandboxLogLine>? lines, int executorDropped, IReadOnlyList<string> needles, int maxBytes, bool growing)
    {
        var dropped = executorDropped;
        var used = 0;
        var written = 0L;
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var line in lines ?? [])
            {
                var text = CallAnswers.RedactText(Storable(line.Line), needles);
                var (level, message, fields, fieldsDropped) = Read(text, line.Stream, needles, growing);
                dropped += fieldsDropped;
                var size = Encoding.UTF8.GetByteCount(message) + (fields?.Length ?? 0);
                if (used + size > maxBytes)
                {
                    dropped++;
                    continue;
                }

                used += size;
                written += Encoding.UTF8.GetByteCount(message) + (fields is null ? 0 : Written(Encoding.UTF8.GetBytes(fields)));
                writer.WriteStartObject();
                writer.WriteString("at", line.At);
                writer.WriteString("stream", line.Stream);
                writer.WriteString("level", level);
                writer.WriteString("message", message);
                writer.WritePropertyName("fields");
                if (fields is null)
                {
                    writer.WriteNullValue();
                }
                else
                {
                    writer.WriteRawValue(fields, skipInputValidation: true);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return (new ShapedLogs(Encoding.UTF8.GetString(buffer.WrittenSpan), dropped), written);
    }

    /// <summary>The values to replace, each also as JSON would escape it, longest first.</summary>
    public static IReadOnlyList<string> Needles(IEnumerable<string> secretValues, string key, string? userToken)
    {
        var raw = secretValues.Where(v => Encoding.UTF8.GetByteCount(v) >= MinSecretBytes).Append(key);
        if (!string.IsNullOrEmpty(userToken))
        {
            raw = raw.Append(userToken);
        }

        var all = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in raw)
        {
            all.Add(value);
            all.Add(JsonEncodedText.Encode(value).Value);
            all.Add(JsonEncodedText.Encode(value, Relaxed).Value);
        }

        return [.. all.Where(v => v.Length > 0).OrderByDescending(v => v.Length)];
    }

    private static (string Level, string Message, string? Fields, int Dropped) Read(string text, string stream, IReadOnlyList<string> needles, bool growing)
    {
        // The patterns run on the whole line only when it stays text: on a JSON line they run on each value, so they never break its JSON.
        (string, string, string?, int) Plain() => (stream == "stderr" ? "error" : "info", CredentialPatterns.Redact(text), null, 0);
        if (text.Length == 0 || text[0] != '{' || Encoding.UTF8.GetByteCount(text) > MaxJsonLineBytes)
        {
            return Plain();
        }

        try
        {
            using var document = JsonDocument.Parse(text, Nesting);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Plain();
            }

            string? messageName = null;
            if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
            {
                messageName = "message";
            }
            else if (root.TryGetProperty("msg", out var m2) && m2.ValueKind == JsonValueKind.String)
            {
                messageName = "msg";
            }

            if (messageName is null)
            {
                return Plain();
            }

            var level = root.TryGetProperty("level", out var l) && l.ValueKind == JsonValueKind.String ? Level(l.GetString()!) : "info";
            var message = Clean(root.GetProperty(messageName).GetString()!, needles);
            var buffer = new ArrayBufferWriter<byte>();
            var any = false;
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                foreach (var property in root.EnumerateObject())
                {
                    if (property.NameEquals(messageName) || property.NameEquals("level"))
                    {
                        continue;
                    }

                    any = true;
                    writer.WritePropertyName(Clean(property.Name, needles));
                    WriteField(writer, property, needles, growing);
                }

                writer.WriteEndObject();
            }

            if (!any)
            {
                return (level, message, null, 0);
            }

            if (growing && Written(buffer.WrittenSpan) > MaxFieldsBytes * JsonText.MaxWrittenGrowth)
            {
                return Read(text, stream, needles, growing: false);
            }

            return buffer.WrittenCount > MaxFieldsBytes
                ? (level, message, null, 1)
                : (level, message, Encoding.UTF8.GetString(buffer.WrittenSpan), 0);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // No JSON, or a name or string in it that is no text, such as half of a surrogate pair.
            return Plain();
        }
    }

    private static void WriteRedacted(Utf8JsonWriter writer, JsonElement element, IReadOnlyList<string> needles, bool growing)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                writer.WriteStringValue(Clean(element.GetString()!, needles));
                break;
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(Clean(property.Name, needles));
                    WriteField(writer, property, needles, growing);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteRedacted(writer, item, needles, growing);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.Number when !JsonText.NumbersFit(element) || (!growing && !JsonText.WrittenFits(element, element.GetRawText().Length)):
                writer.WriteStringValue(element.GetRawText());
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    // Spec 0065, AC-4: the exact values first (only this call knows them), then the shared credential patterns.
    private static string Clean(string text, IReadOnlyList<string> needles) =>
        CredentialPatterns.Redact(CallAnswers.RedactText(Storable(text), needles));

    // Postgres refuses U+0000 in text and jsonb, which would cost the whole run row. Replaced before the redaction, so taking it
    // out never joins the halves of a value the patterns did not know.
    private static string Storable(string text) => text.Replace('\0', '\uFFFD');

    // Postgres also writes a space after each comma and colon, and logs.entries refuses fields past this length.
    private static long Written(ReadOnlySpan<byte> fields) => JsonText.WrittenLength(fields) + fields.Count((byte)',') + fields.Count((byte)':');

    // A sensitive member name hides its whole value (spec 0065, AC-4).
    private static void WriteField(Utf8JsonWriter writer, JsonProperty property, IReadOnlyList<string> needles, bool growing)
    {
        if (CredentialPatterns.IsSensitiveName(property.Name) && property.Value.ValueKind is not JsonValueKind.Null)
        {
            writer.WriteStringValue(CredentialPatterns.Redacted);
            return;
        }

        WriteRedacted(writer, property.Value, needles, growing);
    }

    /// <summary>A structured line's level (AC-13).</summary>
    public static string Level(string text) => text.ToLowerInvariant() switch
    {
        "trace" or "debug" => "debug",
        "warn" or "warning" => "warn",
        "error" or "fatal" or "critical" => "error",
        _ => "info",
    };
}
