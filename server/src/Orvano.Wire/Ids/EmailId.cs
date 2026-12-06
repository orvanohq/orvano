using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>One auth email sent for a project (spec 0017): its record in <c>email.messages</c> and its <c>Message-ID</c>. Renders as <c>eml_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<EmailId>))]
public readonly record struct EmailId : IOrvanoId<EmailId>
{
    private EmailId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "eml";

    /// <inheritdoc />
    public static string Kind => "email";

    /// <inheritdoc />
    public static string KindWithArticle => "an email";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static EmailId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static EmailId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static EmailId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<EmailId>(s);

    /// <inheritdoc />
    public static EmailId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<EmailId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out EmailId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out EmailId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>eml_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
