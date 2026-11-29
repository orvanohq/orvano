using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>A user: an end user of one project. Renders as <c>usr_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<UserId>))]
public readonly record struct UserId : IOrvanoId<UserId>
{
    private UserId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "usr";

    /// <inheritdoc />
    public static string Kind => "user";

    /// <inheritdoc />
    public static string KindWithArticle => "a user";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static UserId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static UserId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static UserId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<UserId>(s);

    /// <inheritdoc />
    public static UserId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<UserId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out UserId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out UserId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>usr_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
