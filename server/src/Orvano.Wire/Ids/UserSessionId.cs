using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>An end user's session in one project (spec 0016): the <c>sid</c> of its access tokens. Renders as <c>uss_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<UserSessionId>))]
public readonly record struct UserSessionId : IOrvanoId<UserSessionId>
{
    private UserSessionId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "uss";

    /// <inheritdoc />
    public static string Kind => "user session";

    /// <inheritdoc />
    public static string KindWithArticle => "a user session";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static UserSessionId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static UserSessionId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static UserSessionId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<UserSessionId>(s);

    /// <inheritdoc />
    public static UserSessionId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<UserSessionId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out UserSessionId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out UserSessionId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>uss_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
