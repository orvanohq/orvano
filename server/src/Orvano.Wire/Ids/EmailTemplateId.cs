using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of an email template (spec 0054). Renders as <c>tpl_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<EmailTemplateId>))]
public readonly record struct EmailTemplateId : IOrvanoId<EmailTemplateId>
{
    private EmailTemplateId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "tpl";

    /// <inheritdoc />
    public static string Kind => "email template";

    /// <inheritdoc />
    public static string KindWithArticle => "an email template";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static EmailTemplateId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static EmailTemplateId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static EmailTemplateId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<EmailTemplateId>(s);

    /// <inheritdoc />
    public static EmailTemplateId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<EmailTemplateId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out EmailTemplateId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out EmailTemplateId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>tpl_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
