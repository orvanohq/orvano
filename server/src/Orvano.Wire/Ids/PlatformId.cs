using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>A platform: a web origin or app bundle allowed to call a project. Renders as <c>plt_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<PlatformId>))]
public readonly record struct PlatformId : IOrvanoId<PlatformId>
{
    private PlatformId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "plt";

    /// <inheritdoc />
    public static string Kind => "platform";

    /// <inheritdoc />
    public static string KindWithArticle => "a platform";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static PlatformId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static PlatformId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static PlatformId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<PlatformId>(s);

    /// <inheritdoc />
    public static PlatformId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<PlatformId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out PlatformId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out PlatformId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>plt_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
