using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of one email send to users or a topic (spec 0054). Renders as <c>snd_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<EmailSendId>))]
public readonly record struct EmailSendId : IOrvanoId<EmailSendId>
{
    private EmailSendId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "snd";

    /// <inheritdoc />
    public static string Kind => "email send";

    /// <inheritdoc />
    public static string KindWithArticle => "an email send";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static EmailSendId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static EmailSendId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static EmailSendId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<EmailSendId>(s);

    /// <inheritdoc />
    public static EmailSendId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<EmailSendId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out EmailSendId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out EmailSendId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>snd_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
