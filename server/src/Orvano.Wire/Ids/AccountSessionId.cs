using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>A console sign in session of one account (spec 0010). Renders as <c>ses_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<AccountSessionId>))]
public readonly record struct AccountSessionId : IOrvanoId<AccountSessionId>
{
    private AccountSessionId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "ses";

    /// <inheritdoc />
    public static string Kind => "account session";

    /// <inheritdoc />
    public static string KindWithArticle => "an account session";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static AccountSessionId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static AccountSessionId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static AccountSessionId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<AccountSessionId>(s);

    /// <inheritdoc />
    public static AccountSessionId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<AccountSessionId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out AccountSessionId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out AccountSessionId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>ses_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
