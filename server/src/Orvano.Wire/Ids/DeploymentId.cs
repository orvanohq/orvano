using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of a function deployment (spec 0060). Renders as <c>dpl_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<DeploymentId>))]
public readonly record struct DeploymentId : IOrvanoId<DeploymentId>
{
    private DeploymentId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "dpl";

    /// <inheritdoc />
    public static string Kind => "function deployment";

    /// <inheritdoc />
    public static string KindWithArticle => "a function deployment";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static DeploymentId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static DeploymentId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static DeploymentId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<DeploymentId>(s);

    /// <inheritdoc />
    public static DeploymentId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<DeploymentId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out DeploymentId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out DeploymentId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>dpl_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
