using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of an email topic (spec 0054). Renders as <c>tpc_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<EmailTopicId>))]
public readonly record struct EmailTopicId : IOrvanoId<EmailTopicId>
{
    private EmailTopicId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "tpc";

    /// <inheritdoc />
    public static string Kind => "email topic";

    /// <inheritdoc />
    public static string KindWithArticle => "an email topic";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static EmailTopicId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static EmailTopicId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static EmailTopicId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<EmailTopicId>(s);

    /// <inheritdoc />
    public static EmailTopicId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<EmailTopicId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out EmailTopicId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out EmailTopicId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>tpc_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
