using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of a resumable upload (spec 0045). Renders as <c>upl_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<UploadId>))]
public readonly record struct UploadId : IOrvanoId<UploadId>
{
    private UploadId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "upl";

    /// <inheritdoc />
    public static string Kind => "upload";

    /// <inheritdoc />
    public static string KindWithArticle => "a resumable upload";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static UploadId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static UploadId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static UploadId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<UploadId>(s);

    /// <inheritdoc />
    public static UploadId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<UploadId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out UploadId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out UploadId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>upl_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
