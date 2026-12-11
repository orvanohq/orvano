using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of a webhook message, one event for one endpoint (spec 0057); it is the <c>webhook-id</c> header. Renders as <c>msg_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<WebhookMessageId>))]
public readonly record struct WebhookMessageId : IOrvanoId<WebhookMessageId>
{
    private WebhookMessageId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "msg";

    /// <inheritdoc />
    public static string Kind => "webhook message";

    /// <inheritdoc />
    public static string KindWithArticle => "a webhook message";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static WebhookMessageId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static WebhookMessageId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static WebhookMessageId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<WebhookMessageId>(s);

    /// <inheritdoc />
    public static WebhookMessageId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<WebhookMessageId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out WebhookMessageId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out WebhookMessageId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>msg_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
