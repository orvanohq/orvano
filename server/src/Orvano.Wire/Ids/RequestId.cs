using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>One API request, for tracing and support. Renders as <c>req_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<RequestId>))]
public readonly record struct RequestId : IOrvanoId<RequestId>
{
    private RequestId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "req";

    /// <inheritdoc />
    public static string Kind => "request";

    /// <inheritdoc />
    public static string KindWithArticle => "a request";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static RequestId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static RequestId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static RequestId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<RequestId>(s);

    /// <inheritdoc />
    public static RequestId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<RequestId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out RequestId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out RequestId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>req_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
