using System.Text.Json;
using System.Text.Json.Nodes;

namespace Orvano.Executor.Guard;

/// <summary>
/// One JSON object read strictly (spec 0101, AC-12). Docker ignores the case of a name and takes the last of two, so a
/// name counts only when written exactly as Docker's API writes it, once, and only when a check asked for it:
/// <see cref="Done"/> refuses every other one. What the checks accept is copied to <see cref="Output"/>, the body sent on.
/// </summary>
internal sealed class StrictObject
{
    private const int MaxNamedField = 40;
    private readonly string _path;
    private readonly Dictionary<string, JsonElement> _left = new(StringComparer.Ordinal);

    public StrictObject(JsonElement element, string path)
    {
        _path = path;
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new GuardRefusal(path.Length == 0 ? "the body is not a JSON object" : path);
        }

        foreach (var property in element.EnumerateObject())
        {
            if (!_left.TryAdd(property.Name, property.Value))
            {
                throw Refuse(property.Name);
            }
        }
    }

    public JsonObject Output { get; } = [];

    /// <summary>Parses a whole body, comments, trailing commas and deep nesting refused.</summary>
    public static StrictObject Parse(JsonDocument document) => new(document.RootElement, "");

    public bool Has(string name) => _left.ContainsKey(name);

    public string Text(string name, Func<string, bool> accept)
    {
        var value = TextOf(Take(name), name);
        Need(accept(value), name);
        Output[name] = value;
        return value;
    }

    public void OptionalText(string name)
    {
        if (Has(name))
        {
            Text(name, _ => true);
        }
    }

    public void Texts(string name, Func<IReadOnlyList<string>, bool> accept)
    {
        var element = Take(name);
        Need(element.ValueKind == JsonValueKind.Array, name);
        var values = element.EnumerateArray().Select(item => TextOf(item, name)).ToList();
        Need(accept(values), name);
        Output[name] = new JsonArray([.. values.Select(v => (JsonNode?)JsonValue.Create(v))]);
    }

    public bool Flag(string name, Func<bool, bool> accept)
    {
        var element = Take(name);
        Need(element.ValueKind is JsonValueKind.True or JsonValueKind.False, name);
        var value = element.GetBoolean();
        Need(accept(value), name);
        Output[name] = value;
        return value;
    }

    public void Flag(string name, bool expected) => Flag(name, value => value == expected);

    public long Number(string name, Func<long, bool> accept)
    {
        var element = Take(name);
        Need(element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out _), name);
        var value = element.GetInt64();
        Need(accept(value), name);
        Output[name] = value;
        return value;
    }

    /// <summary>An object with checks of its own.</summary>
    public void Object(string name, Action<StrictObject> check)
    {
        var child = new StrictObject(Take(name), PathOf(name));
        check(child);
        child.Done();
        Output[name] = child.Output;
    }

    /// <summary>A list of objects, each with the same checks.</summary>
    public void Objects(string name, int min, int max, Action<StrictObject> check)
    {
        var element = Take(name);
        Need(element.ValueKind == JsonValueKind.Array && element.GetArrayLength() >= min && element.GetArrayLength() <= max, name);
        var items = new JsonArray();
        foreach (var item in element.EnumerateArray())
        {
            var child = new StrictObject(item, PathOf(name));
            check(child);
            child.Done();
            items.Add((JsonNode)child.Output);
        }

        Output[name] = items;
    }

    /// <summary>Refuses the first name no check asked for.</summary>
    public void Done()
    {
        foreach (var name in _left.Keys)
        {
            throw Refuse(name);
        }
    }

    public GuardRefusal Refuse(string name) => new(PathOf(name));

    private JsonElement Take(string name) => _left.Remove(name, out var element) ? element : throw Refuse(name);

    private void Need(bool ok, string name)
    {
        if (!ok)
        {
            throw Refuse(name);
        }
    }

    private string TextOf(JsonElement element, string name)
    {
        Need(element.ValueKind == JsonValueKind.String, name);
        try
        {
            return element.GetString()!;
        }
        catch (InvalidOperationException)
        {
            // An escape that is no text, such as half of a surrogate pair.
            throw Refuse(name);
        }
    }

    // A name comes from the sender, so only one that reads like a field reaches the answer and the log.
    private string PathOf(string name)
    {
        var shown = name.Length is > 0 and <= MaxNamedField && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
            ? name
            : "a name that is not on the list";
        return _path.Length == 0 ? shown : $"{_path}.{shown}";
    }
}
