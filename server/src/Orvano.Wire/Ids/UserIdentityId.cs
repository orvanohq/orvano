using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>An end user's Google or Apple identity in one project (spec 0022). Renders as <c>idn_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<UserIdentityId>))]
public readonly record struct UserIdentityId : IOrvanoId<UserIdentityId>
{
    private UserIdentityId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "idn";

    /// <inheritdoc />
    public static string Kind => "user identity";

    /// <inheritdoc />
    public static string KindWithArticle => "a user identity";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static UserIdentityId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static UserIdentityId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static UserIdentityId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<UserIdentityId>(s);

    /// <inheritdoc />
    public static UserIdentityId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<UserIdentityId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out UserIdentityId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out UserIdentityId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>idn_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
