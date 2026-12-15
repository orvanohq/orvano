using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of a project rows restore (spec 0092). Renders as <c>rst_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<RestoreId>))]
public readonly record struct RestoreId : IOrvanoId<RestoreId>
{
    private RestoreId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "rst";

    /// <inheritdoc />
    public static string Kind => "restore";

    /// <inheritdoc />
    public static string KindWithArticle => "a project restore";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static RestoreId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static RestoreId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static RestoreId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<RestoreId>(s);

    /// <inheritdoc />
    public static RestoreId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<RestoreId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out RestoreId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out RestoreId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>rst_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
