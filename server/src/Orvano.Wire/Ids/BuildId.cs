using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of a function build (spec 0055). Renders as <c>bld_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<BuildId>))]
public readonly record struct BuildId : IOrvanoId<BuildId>
{
    private BuildId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "bld";

    /// <inheritdoc />
    public static string Kind => "function build";

    /// <inheritdoc />
    public static string KindWithArticle => "a function build";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static BuildId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static BuildId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static BuildId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<BuildId>(s);

    /// <inheritdoc />
    public static BuildId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<BuildId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out BuildId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out BuildId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>bld_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
