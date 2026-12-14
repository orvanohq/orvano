using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of a custom domain (spec 0083). Renders as <c>dom_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<DomainId>))]
public readonly record struct DomainId : IOrvanoId<DomainId>
{
    private DomainId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "dom";

    /// <inheritdoc />
    public static string Kind => "domain";

    /// <inheritdoc />
    public static string KindWithArticle => "a domain";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static DomainId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static DomainId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static DomainId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<DomainId>(s);

    /// <inheritdoc />
    public static DomainId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<DomainId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out DomainId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out DomainId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>dom_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
