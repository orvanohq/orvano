using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>An organization: the top level owner of projects and members. Renders as <c>org_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<OrganizationId>))]
public readonly record struct OrganizationId : IOrvanoId<OrganizationId>
{
    private OrganizationId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "org";

    /// <inheritdoc />
    public static string Kind => "organization";

    /// <inheritdoc />
    public static string KindWithArticle => "an organization";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static OrganizationId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static OrganizationId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static OrganizationId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<OrganizationId>(s);

    /// <inheritdoc />
    public static OrganizationId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<OrganizationId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out OrganizationId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out OrganizationId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>org_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
