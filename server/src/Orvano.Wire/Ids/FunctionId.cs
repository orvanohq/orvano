using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of a function (spec 0055). Renders as <c>fnc_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<FunctionId>))]
public readonly record struct FunctionId : IOrvanoId<FunctionId>
{
    private FunctionId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "fnc";

    /// <inheritdoc />
    public static string Kind => "function";

    /// <inheritdoc />
    public static string KindWithArticle => "a function";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static FunctionId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static FunctionId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static FunctionId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<FunctionId>(s);

    /// <inheritdoc />
    public static FunctionId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<FunctionId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out FunctionId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out FunctionId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>fnc_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
