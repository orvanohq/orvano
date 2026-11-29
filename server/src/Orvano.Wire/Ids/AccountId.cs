using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>An account: a person who signs in to the console. Renders as <c>acc_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<AccountId>))]
public readonly record struct AccountId : IOrvanoId<AccountId>
{
    private AccountId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "acc";

    /// <inheritdoc />
    public static string Kind => "account";

    /// <inheritdoc />
    public static string KindWithArticle => "an account";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static AccountId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static AccountId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static AccountId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<AccountId>(s);

    /// <inheritdoc />
    public static AccountId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<AccountId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out AccountId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out AccountId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>acc_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
