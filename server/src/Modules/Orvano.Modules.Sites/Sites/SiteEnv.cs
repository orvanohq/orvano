using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Wire.Errors;
using Orvano.Wire.Json;

namespace Orvano.Modules.Sites.Sites;

/// <summary>
/// A site environment's variables (spec 0076, AC-9): an object of names to strings, such as
/// <c>{"API_URL": "https://api.example.com"}</c>. Each name is A to Z, digits and _, starting with a letter, at most 64
/// characters and not starting with ORVANO_; each value a string of at most 4 KiB. The values are public: the site's pages
/// read them from <c>/__orvano/env.js</c>, so never put a secret here.
/// </summary>
[FreeFormObject]
[JsonConverter(typeof(SiteEnvVarsConverter))]
internal sealed class SiteEnvVars
{
    public SiteEnvVars(JsonElement sent) => Sent = sent;

    public SiteEnvVars(IReadOnlyDictionary<string, string> values) => Values = values;

    /// <summary>The JSON object as sent, on a request.</summary>
    public JsonElement? Sent { get; }

    /// <summary>The checked values, on an answer.</summary>
    public IReadOnlyDictionary<string, string>? Values { get; }
}

/// <summary>Reads only a JSON object into <see cref="SiteEnvVars"/>; its values are checked by <see cref="SiteEnv"/>.</summary>
internal sealed class SiteEnvVarsConverter : JsonConverter<SiteEnvVars>
{
    public override SiteEnvVars Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = JsonText.ParseValue(ref reader);
        return value.ValueKind == JsonValueKind.Object ? new SiteEnvVars(value) : throw new JsonException("An environment is a JSON object of strings.");
    }

    public override void Write(Utf8JsonWriter writer, SiteEnvVars value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        if (value.Values is { } values)
        {
            SiteEnv.Write(writer, values, null);
        }
        else
        {
            value.Sent!.Value.WriteTo(writer);
        }
    }
}

/// <summary>
/// The environment variable rules and texts of spec 0076 (AC-9). Errors name the rule and the variable, never a value.
/// </summary>
internal static partial class SiteEnv
{
    public const int MaxValueBytes = 4096;

    public const string EnvironmentName = "ORVANO_ENVIRONMENT";

    public static readonly IReadOnlyDictionary<string, string> Empty = new SortedDictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Checks one environment; adds a <c>request.validation_failed</c> error for a value that is not a string and returns the rest.</summary>
    public static SortedDictionary<string, string>? Parse(SiteEnvVars? vars, string field, List<FieldError> typeErrors)
    {
        if (vars?.Sent is not { } sent)
        {
            return null;
        }

        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in sent.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String)
            {
                typeErrors.Add(new FieldError("body", field, "invalid_type", $"The value of {Shown(property.Name)} must be a string."));
                continue;
            }

            values[property.Name] = property.Value.GetString()!;
        }

        return values;
    }

    /// <summary>The first rule <paramref name="values"/> breaks, naming the variable, or null.</summary>
    public static string? Check(IReadOnlyDictionary<string, string> values, string field, SiteEnvOptions limits)
    {
        if (values.Count > limits.MaxVars)
        {
            return $"{field} holds {values.Count} variables; this instance allows at most {limits.MaxVars} (Sites:Env:MaxVars).";
        }

        long total = 0;
        foreach (var (name, value) in values)
        {
            if (!NameRule().IsMatch(name))
            {
                return $"{field} has a variable named {Shown(name)}: a name is A to Z, digits and _, starting with a letter, at most 64 characters.";
            }

            if (name.StartsWith("ORVANO_", StringComparison.Ordinal))
            {
                return $"{field} has a variable named {name}: names starting with ORVANO_ are Orvano's own.";
            }

            var bytes = Encoding.UTF8.GetByteCount(value);
            if (bytes > MaxValueBytes)
            {
                return $"{field} has a value of {name} over {MaxValueBytes} bytes.";
            }

            if (value.Contains('\0', StringComparison.Ordinal))
            {
                return $"{field} has a value of {name} with a null character (\\u0000), which no environment holds.";
            }

            total += Encoding.UTF8.GetByteCount(name) + bytes;
        }

        return total > limits.MaxBytes
            ? $"{field} holds {total} bytes of names and values; this instance allows at most {limits.MaxBytes} (Sites:Env:MaxBytes)."
            : null;
    }

    /// <summary>The stored form: a JSON object of the values.</summary>
    public static string ToJson(IReadOnlyDictionary<string, string> values)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, values, null);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Reads the stored form back, in ordinal name order.</summary>
    public static SortedDictionary<string, string> FromJson(string json)
    {
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        using var document = JsonDocument.Parse(json);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                values[property.Name] = property.Value.GetString()!;
            }
        }

        return values;
    }

    /// <summary>
    /// The text a page reads (AC-9): the values plus <c>ORVANO_ENVIRONMENT</c>, names in ordinal order, written with the
    /// default encoder, which escapes <c>&lt;</c>, <c>&gt;</c> and <c>&amp;</c>, so it cannot close a <c>&lt;script&gt;</c>.
    /// </summary>
    public static EnvTexts Texts(IReadOnlyDictionary<string, string> values, bool production)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            Write(writer, values, production ? "production" : "preview");
        }

        var json = Encoding.UTF8.GetString(buffer.WrittenSpan);
        var script = $"window.__ORVANO_ENV__ = Object.freeze({json});\n";
        return new EnvTexts(Encoding.UTF8.GetBytes(script), Tag(script), Encoding.UTF8.GetBytes(json), Tag(json));
    }

    /// <summary>The variable names, in ordinal order, for events and audit rows.</summary>
    public static IReadOnlyList<string> Names(IReadOnlyDictionary<string, string> values) => [.. values.Keys.Order(StringComparer.Ordinal)];

    internal static void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, string> values, string? environment)
    {
        var all = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in values)
        {
            all[name] = value;
        }

        if (environment is not null)
        {
            all[EnvironmentName] = environment;
        }

        writer.WriteStartObject();
        foreach (var (name, value) in all)
        {
            writer.WriteString(name, value);
        }

        writer.WriteEndObject();
    }

    /// <summary>A name as it may appear in an error: cut short, never a value.</summary>
    private static string Shown(string name) => name.Length <= 64 ? $"'{name}'" : $"'{name[..64]}...'";

    private static string Tag(string text) => $"\"{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))}\"";

    [GeneratedRegex("^[A-Z][A-Z0-9_]{0,63}\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NameRule();
}

/// <summary>The two env answers of one address (AC-9), with their strong ETags.</summary>
internal sealed record EnvTexts(byte[] Script, string ScriptTag, byte[] Json, string JsonTag);
