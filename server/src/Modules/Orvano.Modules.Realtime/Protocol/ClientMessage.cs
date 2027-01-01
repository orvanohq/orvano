using System.Text.Json;
using System.Text.RegularExpressions;
using Orvano.Wire.Json;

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
            document = JsonText.Parse(frame, new JsonDocumentOptions { MaxDepth = 16 });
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
    public bool TryGetString(string name, out string? value) => TryGetString(Root, name, out value);

    /// <summary>The field, when present and not null.</summary>
    public JsonElement? Field(string name) => Field(Root, name);

    /// <summary>Reads an optional string field of an object, such as a <c>resume</c> entry.</summary>
    public static bool TryGetString(JsonElement element, string name, out string? value)
    {
        value = null;
        if (!element.TryGetProperty(name, out var field) || field.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (field.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = field.GetString();
        return true;
    }

    /// <summary>A field of an object, when present and not null.</summary>
    public static JsonElement? Field(JsonElement element, string name) =>
        element.TryGetProperty(name, out var field) && field.ValueKind != JsonValueKind.Null ? field : null;

    /// <summary>Whether a subscription ID matches <c>^[A-Za-z0-9_-]{1,64}$</c>.</summary>
    public static bool IsSubscriptionId(string? id) => id is not null && SubscriptionId().IsMatch(id);

    public void Dispose() => _document.Dispose();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SubscriptionId();
}
