using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Wire.Errors;
using Orvano.Wire.Json;

namespace Orvano.Modules.Storage.Files;

/// <summary>A file's own JSON (spec 0041, AC-7): an object of at most 8 KiB as sent, nested at most 32 deep.</summary>
internal static class MetadataRules
{
    public const int MaxBytes = 8 * 1024;

    public const int MaxDepth = 32;

    public const string Empty = "{}";

    /// <summary>Checks metadata sent as text (an upload's <c>metadata</c> part) and answers it as compact JSON.</summary>
    public static FieldError? CheckText(string text, out string json)
    {
        json = Empty;
        if (Encoding.UTF8.GetByteCount(text) > MaxBytes)
        {
            return TooLarge();
        }

        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = MaxDepth });
            return CheckElement(document.RootElement, checkSize: false, out json);
        }
        catch (JsonException)
        {
            return new FieldError("body", "metadata", "invalid_json", $"metadata must be a JSON object nested at most {MaxDepth} deep.");
        }
    }

    /// <summary>Checks metadata sent inside a JSON body (an update); <see langword="null"/> stores <c>{}</c>.</summary>
    public static FieldError? CheckElement(JsonElement? element, bool checkSize, out string json)
    {
        json = Empty;
        if (element is not { } value || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Object)
        {
            return new FieldError("body", "metadata", "invalid_type", "metadata must be a JSON object.");
        }

        if (Depth(value) > MaxDepth)
        {
            return new FieldError("body", "metadata", "invalid_json", $"metadata may be nested at most {MaxDepth} deep.");
        }

        if (!JsonText.IsWhole(value) || JsonText.HoldsNull(value))
        {
            return new FieldError("body", "metadata", "invalid_value", "metadata cannot hold the character \\u0000 or half of a surrogate pair; Postgres refuses them.");
        }

        if (!JsonText.NumbersFit(value))
        {
            return new FieldError("body", "metadata", "invalid_value", $"A number in metadata has at most {JsonText.MaxNumberDigits} digits, its exponent written out.");
        }

        json = value.GetRawText();
        if (checkSize && Encoding.UTF8.GetByteCount(json) > MaxBytes)
        {
            return TooLarge();
        }

        if (!JsonText.WrittenFits(value, MaxBytes))
        {
            return new FieldError("body", "metadata", "too_large",
                $"With every number's exponent written out, metadata is at most {MaxBytes * JsonText.MaxWrittenGrowth} bytes of JSON. Send fewer such numbers, or strings.");
        }

        json = JsonNode.Parse(json)!.ToJsonString();
        return null;
    }

    /// <summary>Whether two JSON texts hold the same value (Postgres <c>jsonb</c> reorders keys, so text compare is not enough).</summary>
    public static bool SameJson(string left, string right)
    {
        using var a = JsonDocument.Parse(left);
        using var b = JsonDocument.Parse(right);
        return JsonElement.DeepEquals(a.RootElement, b.RootElement);
    }

    private static int Depth(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => 1 + element.EnumerateObject().Select(p => Depth(p.Value)).DefaultIfEmpty(0).Max(),
        JsonValueKind.Array => 1 + element.EnumerateArray().Select(Depth).DefaultIfEmpty(0).Max(),
        _ => 0,
    };

    private static FieldError TooLarge() =>
        new("body", "metadata", "too_large", $"metadata is at most {MaxBytes} bytes of JSON.");
}
