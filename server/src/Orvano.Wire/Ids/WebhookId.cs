using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of a webhook endpoint (spec 0057). Renders as <c>whk_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<WebhookId>))]
public readonly record struct WebhookId : IOrvanoId<WebhookId>
{
    private WebhookId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "whk";

    /// <inheritdoc />
    public static string Kind => "webhook";

    /// <inheritdoc />
    public static string KindWithArticle => "a webhook";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static WebhookId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static WebhookId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static WebhookId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<WebhookId>(s);

    /// <inheritdoc />
    public static WebhookId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<WebhookId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out WebhookId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out WebhookId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>whk_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
