using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>A member: one account's role in one organization. Renders as <c>mem_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<MemberId>))]
public readonly record struct MemberId : IOrvanoId<MemberId>
{
    private MemberId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "mem";

    /// <inheritdoc />
    public static string Kind => "member";

    /// <inheritdoc />
    public static string KindWithArticle => "a member";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static MemberId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static MemberId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static MemberId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<MemberId>(s);

    /// <inheritdoc />
    public static MemberId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<MemberId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out MemberId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out MemberId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>mem_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
