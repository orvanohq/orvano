using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>One domain event in the outbox. Renders as <c>evt_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<EventId>))]
public readonly record struct EventId : IOrvanoId<EventId>
{
    private EventId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "evt";

    /// <inheritdoc />
    public static string Kind => "event";

    /// <inheritdoc />
    public static string KindWithArticle => "an event";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static EventId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static EventId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static EventId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<EventId>(s);

    /// <inheritdoc />
    public static EventId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<EventId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out EventId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out EventId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>evt_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
