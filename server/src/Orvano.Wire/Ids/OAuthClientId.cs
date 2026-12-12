using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The row ID of an OAuth client of the MCP server (spec 0063). A registered client uses it as its <c>client_id</c>. Renders as <c>oac_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<OAuthClientId>))]
public readonly record struct OAuthClientId : IOrvanoId<OAuthClientId>
{
    private OAuthClientId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "oac";

    /// <inheritdoc />
    public static string Kind => "OAuth client";

    /// <inheritdoc />
    public static string KindWithArticle => "an OAuth client";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static OAuthClientId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static OAuthClientId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static OAuthClientId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<OAuthClientId>(s);

    /// <inheritdoc />
    public static OAuthClientId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<OAuthClientId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out OAuthClientId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out OAuthClientId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>oac_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
