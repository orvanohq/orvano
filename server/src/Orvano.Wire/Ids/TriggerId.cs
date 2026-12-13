using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of a function trigger, an event or a cron trigger (spec 0064). Renders as <c>trg_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<TriggerId>))]
public readonly record struct TriggerId : IOrvanoId<TriggerId>
{
    private TriggerId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "trg";

    /// <inheritdoc />
    public static string Kind => "function trigger";

    /// <inheritdoc />
    public static string KindWithArticle => "a function trigger";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static TriggerId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static TriggerId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static TriggerId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<TriggerId>(s);

    /// <inheritdoc />
    public static TriggerId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<TriggerId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out TriggerId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out TriggerId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>trg_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
