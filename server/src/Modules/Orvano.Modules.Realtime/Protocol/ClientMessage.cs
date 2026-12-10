using System.Text.Json;
using System.Text.RegularExpressions;

namespace Orvano.Modules.Realtime.Protocol;

/// <summary>
/// One message from a client (spec 0042, "Protocol"): a JSON object with a string <c>type</c>. Unknown fields are
/// ignored; a field of the wrong kind is reported by the accessors.
/// </summary>
internal sealed partial class ClientMessage : IDisposable
{
    private readonly JsonDocument _document;

    private ClientMessage(JsonDocument document, string type)
    {
        _document = document;
        Type = type;
    }

    public string Type { get; }

    public JsonElement Root => _document.RootElement;

    /// <summary>Parses a frame, or answers why it is not a message.</summary>
    public static ClientMessage? TryParse(ReadOnlyMemory<byte> frame, out string? problem)
    {
        problem = null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(frame, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            problem = "The message is not valid JSON.";
            return null;
        }

        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String)
        {
            document.Dispose();
            problem = "A message is a JSON object with a string type.";
            return null;
        }

        return new ClientMessage(document, type.GetString()!);
    }

    /// <summary>Reads an optional string field; false when it is present but not a string (or null).</summary>
    public bool TryGetString(string name, out string? value)
    {
        value = null;
        if (!Root.TryGetProperty(name, out var element) || element.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = element.GetString();
        return true;
    }

    /// <summary>The field, when present and not null.</summary>
    public JsonElement? Field(string name) =>
        Root.TryGetProperty(name, out var element) && element.ValueKind != JsonValueKind.Null ? element : null;

    /// <summary>Whether a subscription ID matches <c>^[A-Za-z0-9_-]{1,64}$</c>.</summary>
    public static bool IsSubscriptionId(string? id) => id is not null && SubscriptionId().IsMatch(id);

    public void Dispose() => _document.Dispose();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SubscriptionId();
}
