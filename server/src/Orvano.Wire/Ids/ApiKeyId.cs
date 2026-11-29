using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The row ID of an API key. Never the secret, which starts with <c>ork_</c>. Renders as <c>key_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<ApiKeyId>))]
public readonly record struct ApiKeyId : IOrvanoId<ApiKeyId>
{
    private ApiKeyId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "key";

    /// <inheritdoc />
    public static string Kind => "API key";

    /// <inheritdoc />
    public static string KindWithArticle => "an API key";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static ApiKeyId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static ApiKeyId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static ApiKeyId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<ApiKeyId>(s);

    /// <inheritdoc />
    public static ApiKeyId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<ApiKeyId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out ApiKeyId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out ApiKeyId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>key_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
