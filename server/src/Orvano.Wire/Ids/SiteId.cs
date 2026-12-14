using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of a site (spec 0076). Renders as <c>sit_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<SiteId>))]
public readonly record struct SiteId : IOrvanoId<SiteId>
{
    private SiteId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "sit";

    /// <inheritdoc />
    public static string Kind => "site";

    /// <inheritdoc />
    public static string KindWithArticle => "a site";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static SiteId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static SiteId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static SiteId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<SiteId>(s);

    /// <inheritdoc />
    public static SiteId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<SiteId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out SiteId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out SiteId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>sit_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
