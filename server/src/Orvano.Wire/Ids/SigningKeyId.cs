using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>A project's token signing key (spec 0012). Its text is the key's <c>kid</c>. Renders as <c>sgk_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<SigningKeyId>))]
public readonly record struct SigningKeyId : IOrvanoId<SigningKeyId>
{
    private SigningKeyId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "sgk";

    /// <inheritdoc />
    public static string Kind => "signing key";

    /// <inheritdoc />
    public static string KindWithArticle => "a signing key";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static SigningKeyId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static SigningKeyId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static SigningKeyId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<SigningKeyId>(s);

    /// <inheritdoc />
    public static SigningKeyId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<SigningKeyId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out SigningKeyId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out SigningKeyId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>sgk_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
