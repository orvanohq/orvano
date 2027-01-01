using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Orvano.Sdk;

/// <summary>
/// A model that remembers which of its optional nullable properties were assigned (spec 0073, AC-4): an assigned one is
/// sent even when <c>null</c>, which clears it on <c>PATCH</c>; one left out is not sent. The generated models implement it.
/// </summary>
public interface IOrvanoPresence
{
    /// <summary>Whether the property with this wire name was assigned.</summary>
    /// <param name="wireName">The property's name on the wire.</param>
    bool IsSet(string wireName);
}

/// <summary>A value that is a string on the wire, such as an open enum; a typed filter takes it as its string.</summary>
public interface IOrvanoValue
{
    /// <summary>The value on the wire.</summary>
    string Value { get; }
}

/// <summary>An open enum: a string the server sends, with named known values (spec 0073, AC-4).</summary>
/// <typeparam name="TSelf">The enum struct itself.</typeparam>
public interface IOrvanoEnumValue<TSelf> : IOrvanoValue
    where TSelf : struct, IOrvanoEnumValue<TSelf>
{
    /// <summary>Wraps a wire value, known or not.</summary>
    /// <param name="value">The value on the wire.</param>
    static abstract TSelf From(string value);
}

/// <summary>Reads and writes an open enum as its string (spec 0073, AC-4). A value the server added later still reads.</summary>
/// <typeparam name="T">The enum struct.</typeparam>
public sealed class OrvanoEnumConverter<T> : JsonConverter<T>
    where T : struct, IOrvanoEnumValue<T>
{
    /// <inheritdoc />
    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String
            ? T.From(reader.GetString()!)
            : throw new JsonException($"Expected a string for {typeof(T).Name}.");

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.Value);
    }
}

/// <summary>The JSON rules every generated model shares (spec 0073, "The seam"): options, presence and decoding.</summary>
internal static class OrvanoJson
{
    /// <summary>
    /// Options over a source generated context only, with the presence modifier: no reflection, so trimming and Native
    /// AOT keep working.
    /// </summary>
    public static JsonSerializerOptions CreateOptions(IJsonTypeInfoResolver context) =>
        new()
        {
            TypeInfoResolver = context.WithAddedModifier(ApplyPresence),
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.Strict,
            RespectNullableAnnotations = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
        };

    /// <summary>The bytes of a JSON body.</summary>
    public static byte[] Encode<T>(T value, JsonTypeInfo<T> info) => JsonSerializer.SerializeToUtf8Bytes(value, info);

    /// <summary>Decodes a model answer; anything unreadable is an <see cref="OrvanoResponseException"/>.</summary>
    public static T Decode<T>(ApiAnswer answer, JsonTypeInfo<T> info)
    {
        try
        {
            return JsonSerializer.Deserialize(answer.Body, info) ?? throw new JsonException("The answer is null.");
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException)
        {
            throw new OrvanoResponseException(answer.Status, answer.RequestId, error);
        }
    }

    /// <summary>Decodes an answer of the empty schema: any JSON value, or null for no body.</summary>
    public static JsonNode? DecodeNode(ApiAnswer answer)
    {
        if (answer.Body.Length == 0)
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(answer.Body);
        }
        catch (JsonException error)
        {
            throw new OrvanoResponseException(answer.Status, answer.RequestId, error);
        }
    }

    /// <summary>Decodes a page: <c>data</c> with each item read by <paramref name="item"/>, and <c>next_cursor</c>.</summary>
    public static Page<T> DecodePage<T>(ApiAnswer answer, JsonTypeInfo<T> item)
    {
        try
        {
            using var document = JsonDocument.Parse(answer.Body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                throw new JsonException("A page has a data list.");
            }

            var items = new List<T>(data.GetArrayLength());
            foreach (var element in data.EnumerateArray())
            {
                items.Add(element.Deserialize(item) ?? throw new JsonException("A page item is null."));
            }

            string? next = null;
            if (root.TryGetProperty("next_cursor", out var cursor) && cursor.ValueKind != JsonValueKind.Null)
            {
                next = cursor.ValueKind == JsonValueKind.String ? cursor.GetString() : throw new JsonException("next_cursor is a string.");
            }

            return new Page<T>(items, next);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException)
        {
            throw new OrvanoResponseException(answer.Status, answer.RequestId, error);
        }
    }

    /// <summary>The parts of a dry run answer (spec 0007): whether it was one, the status, the result and the effects.</summary>
    public static (bool DryRun, int Status, TResult? Result, TEffects Effects) DecodeDryRun<TResult, TEffects>(
        ApiAnswer answer, JsonTypeInfo<TResult>? result, JsonTypeInfo<TEffects> effects)
    {
        try
        {
            using var document = JsonDocument.Parse(answer.Body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("A dry run answer is an object.");
            }

            var dryRun = root.GetProperty("dry_run").GetBoolean();
            var status = root.GetProperty("status").GetInt32();
            var effectValue = root.GetProperty("effects").Deserialize(effects) ?? throw new JsonException("effects is an object.");
            TResult? value = default;
            if (root.TryGetProperty("result", out var resultElement) && resultElement.ValueKind != JsonValueKind.Null)
            {
                value = result is null ? (TResult?)(object?)JsonNode.Parse(resultElement.GetRawText()) : resultElement.Deserialize(result);
            }

            return (dryRun, status, value, effectValue);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new OrvanoResponseException(answer.Status, answer.RequestId, error);
        }
    }

    /// <summary>
    /// Sends a presence tracked property when it holds a value or was assigned (even to null); leaves out any other
    /// null.
    /// </summary>
    private static void ApplyPresence(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object || !typeof(IOrvanoPresence).IsAssignableFrom(info.Type))
        {
            return;
        }

        foreach (var property in info.Properties)
        {
            var name = property.Name;
            var always = property.ShouldSerialize;
            property.ShouldSerialize = (owner, value) =>
                value is not null ? always?.Invoke(owner, value) ?? true : ((IOrvanoPresence)owner).IsSet(name);
        }
    }
}

/// <summary>Formats query and header values the way the server reads them.</summary>
internal static class OrvanoQuery
{
    /// <summary>The parameters that hold a value, in order.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Of(params ReadOnlySpan<(string Name, string? Value)> parameters)
    {
        var list = new List<KeyValuePair<string, string>>(parameters.Length);
        foreach (var (name, value) in parameters)
        {
            if (value is not null)
            {
                list.Add(new KeyValuePair<string, string>(name, value));
            }
        }

        return list;
    }

    public static string? Format(string? value) => value;

    public static string? Format(long? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string? Format(double? value) => value?.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    public static string? Format(bool? value) => value switch
    {
        null => null,
        true => "true",
        false => "false",
    };

    public static string? Format(DateTimeOffset? value) =>
        value?.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    public static string? Format<T>(T? value)
        where T : struct, IOrvanoValue => value?.Value;
}
