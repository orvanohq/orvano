using System.Text.Json;
using System.Text.Json.Serialization;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Modules.Email.AppTemplates;
using Orvano.Modules.Email.AuthEmails;
using Orvano.Wire.Errors;
using Orvano.Wire.Json;

namespace Orvano.Modules.Email.Sends;

/// <summary>
/// Values for a send's or a template test's custom variables: an object of names to strings, such as
/// <c>{"order_id": "1042"}</c>. At most 50 entries; each name 1 to 40 of a to z and _, and not a built in variable;
/// each value a string of up to 10,000 characters with no NUL character; 100,000 characters in all.
/// </summary>
[FreeFormObject]
[JsonConverter(typeof(EmailVariablesConverter))]
internal sealed class EmailVariables(JsonElement value)
{
    /// <summary>The JSON object as sent.</summary>
    public JsonElement Value { get; } = value;
}

/// <summary>Reads only a JSON object into <see cref="EmailVariables"/>; its values are checked by <see cref="SendVariables"/>.</summary>
internal sealed class EmailVariablesConverter : JsonConverter<EmailVariables>
{
    public override EmailVariables Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = JsonText.ParseValue(ref reader);
        return value.ValueKind == JsonValueKind.Object ? new EmailVariables(value) : throw new JsonException("variables is a JSON object of strings.");
    }

    public override void Write(Utf8JsonWriter writer, EmailVariables value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        value.Value.WriteTo(writer);
    }
}

/// <summary>
/// The variable rules of spec 0056 (AC-4 and AC-7). Errors never quote a value, so no value reaches a problem body.
/// </summary>
internal static class SendVariables
{
    public const int MaxEntries = 50;
    public const int MaxValue = 10_000;
    public const int MaxTotal = 100_000;

    /// <summary>
    /// Checks the shape of <paramref name="variables"/> (entries, names, values, sizes) whether or not the content uses
    /// them, and answers them as a dictionary; <see langword="null"/> when none were sent or any is bad.
    /// </summary>
    public static Dictionary<string, string>? Check(EmailVariables? variables, List<FieldError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (variables is null)
        {
            return null;
        }

        var count = errors.Count;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var entries = 0;
        long total = 0;
        foreach (var property in variables.Value.EnumerateObject())
        {
            entries++;
            var name = property.Name;
            if (AppTemplateRules.IsBuiltIn(name))
            {
                errors.Add(new FieldError("body", "variables", "built_in_variable", $"Orvano sets {{{{{name}}}}} itself."));
                continue;
            }

            if (!AppTemplateRules.IsCustomName(name))
            {
                errors.Add(new FieldError("body", "variables", "invalid_variable", $"A variable name is 1 to {AppTemplateRules.MaxVariableName} of a to z and _."));
                continue;
            }

            if (property.Value.ValueKind != JsonValueKind.String)
            {
                errors.Add(new FieldError("body", "variables", "invalid_value", $"The value of {name} must be a string."));
                continue;
            }

            var value = property.Value.GetString()!;
            if (value.Length > MaxValue || value.Contains('\0', StringComparison.Ordinal))
            {
                errors.Add(new FieldError("body", "variables", "invalid_value", $"The value of {name} must be at most {MaxValue:N0} characters, with no NUL character."));
                continue;
            }

            if (!values.TryAdd(name, value))
            {
                errors.Add(new FieldError("body", "variables", "duplicate", $"{name} is given twice."));
                continue;
            }

            total += value.Length;
        }

        if (entries > MaxEntries)
        {
            errors.Add(new FieldError("body", "variables", "too_many_variables", $"variables holds at most {MaxEntries} entries."));
        }

        if (total > MaxTotal)
        {
            errors.Add(new FieldError("body", "variables", "too_long", $"All values together must be at most {MaxTotal:N0} characters."));
        }

        return errors.Count == count ? values : null;
    }

    /// <summary>
    /// The values the content uses (AC-7): every custom name in <paramref name="names"/> must have one, else one
    /// <c>missing_variable</c> error names them all; entries the content does not use are dropped. Answers
    /// <see langword="null"/> when nothing is used or something is missing.
    /// </summary>
    public static Dictionary<string, string>? Used(IReadOnlyDictionary<string, string>? values, IReadOnlyList<string> names, List<FieldError> errors)
    {
        ArgumentNullException.ThrowIfNull(names);
        ArgumentNullException.ThrowIfNull(errors);
        var missing = names.Where(n => values is null || !values.ContainsKey(n)).Distinct().Order(StringComparer.Ordinal).ToList();
        if (missing.Count > 0)
        {
            errors.Add(new FieldError("body", "variables", "missing_variable",
                $"The content uses {string.Join(", ", missing.Select(n => $"{{{{{n}}}}}"))}: give each a value in variables."));
            return null;
        }

        return names.Count == 0 ? null : names.ToDictionary(n => n, n => values![n], StringComparer.Ordinal);
    }

    /// <summary>The values of a template test (AC-4): a name with no value renders as <c>[name]</c>.</summary>
    public static Dictionary<string, string> ForTest(IReadOnlyDictionary<string, string>? values, IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        return names.ToDictionary(n => n, n => values is not null && values.TryGetValue(n, out var value) ? value : $"[{n}]", StringComparer.Ordinal);
    }

    /// <summary>The <c>jsonb</c> text stored on the send, or <see langword="null"/>.</summary>
    public static string? ToJson(IReadOnlyDictionary<string, string>? values) =>
        values is null || values.Count == 0 ? null : JsonSerializer.Serialize(new Dictionary<string, string>(values, StringComparer.Ordinal), EmailJsonContext.Default.DictionaryStringString);

    /// <summary>The stored values, empty when none.</summary>
    public static IReadOnlyDictionary<string, string> FromJson(string? json) =>
        json is null ? new Dictionary<string, string>(StringComparer.Ordinal) : JsonSerializer.Deserialize(json, EmailJsonContext.Default.DictionaryStringString) ?? [];
}
