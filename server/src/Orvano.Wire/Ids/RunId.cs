using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of one call of a function (spec 0062). Renders as <c>run_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<RunId>))]
public readonly record struct RunId : IOrvanoId<RunId>
{
    private RunId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "run";

    /// <inheritdoc />
    public static string Kind => "function run";

    /// <inheritdoc />
    public static string KindWithArticle => "a function run";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static RunId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static RunId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static RunId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<RunId>(s);

    /// <inheritdoc />
    public static RunId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<RunId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out RunId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out RunId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>run_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
