using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of a site deployment (spec 0076). Renders as <c>sdp_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<SiteDeploymentId>))]
public readonly record struct SiteDeploymentId : IOrvanoId<SiteDeploymentId>
{
    private SiteDeploymentId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "sdp";

    /// <inheritdoc />
    public static string Kind => "site deployment";

    /// <inheritdoc />
    public static string KindWithArticle => "a site deployment";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static SiteDeploymentId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static SiteDeploymentId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static SiteDeploymentId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<SiteDeploymentId>(s);

    /// <inheritdoc />
    public static SiteDeploymentId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<SiteDeploymentId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out SiteDeploymentId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out SiteDeploymentId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>sdp_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
