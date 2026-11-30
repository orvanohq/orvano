using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;

namespace Orvano.Wire.Events;

/// <summary>
/// One event type and what it means. An event exists only as a definition a module registers with <c>AddEvents</c>;
/// the outbox writer takes a definition, never a bare name, and refuses one that is not registered (spec 0007).
/// Every registered definition is listed in <c>contract/events.yaml</c>.
/// </summary>
public abstract partial class EventDefinition
{
    private protected EventDefinition(string type, string summary, string description)
    {
        Type = type;
        Summary = summary;
        Description = description;
    }

    /// <summary>2 or 3 lowercase snake_case parts joined by dots, such as <c>project.created</c>.</summary>
    public string Type { get; }

    /// <summary>One short line, such as "A project was created".</summary>
    public string Summary { get; }

    /// <summary>One to three sentences that say when the event is sent.</summary>
    public string Description { get; }

    /// <summary>The payload's type.</summary>
    public abstract Type PayloadType { get; }

    /// <summary>The payload's source generated JSON metadata.</summary>
    public abstract JsonTypeInfo PayloadTypeInfo { get; }

    /// <summary>Whether a type follows the grammar <c>^[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*){1,2}$</c>.</summary>
    public static bool IsValidType(string? type) => type is not null && TypeGrammar().IsMatch(type);

    /// <inheritdoc />
    public override string ToString() => Type;

    [GeneratedRegex("^[a-z][a-z0-9_]*(\\.[a-z][a-z0-9_]*){1,2}$", RegexOptions.CultureInvariant)]
    private static partial Regex TypeGrammar();
}

/// <summary>An event type with its payload type <typeparamref name="T"/>.</summary>
/// <typeparam name="T">The payload, a type from <c>Orvano.Wire/Events</c>. Never a secret.</typeparam>
public sealed class EventDefinition<T> : EventDefinition
{
    /// <summary>Declares an event. The catalog checks the type, summary and description when the host starts.</summary>
    public EventDefinition(string type, string summary, string description, JsonTypeInfo<T> typeInfo)
        : base(type, summary, description)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        TypeInfo = typeInfo;
    }

    /// <summary>The payload's source generated JSON metadata.</summary>
    public JsonTypeInfo<T> TypeInfo { get; }

    /// <inheritdoc />
    public override Type PayloadType => typeof(T);

    /// <inheritdoc />
    public override JsonTypeInfo PayloadTypeInfo => TypeInfo;
}
