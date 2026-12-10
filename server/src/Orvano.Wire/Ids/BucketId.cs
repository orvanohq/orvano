using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of a storage bucket (spec 0041). Renders as <c>bkt_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<BucketId>))]
public readonly record struct BucketId : IOrvanoId<BucketId>
{
    private BucketId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "bkt";

    /// <inheritdoc />
    public static string Kind => "bucket";

    /// <inheritdoc />
    public static string KindWithArticle => "a bucket";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static BucketId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static BucketId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static BucketId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<BucketId>(s);

    /// <inheritdoc />
    public static BucketId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<BucketId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out BucketId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out BucketId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>bkt_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
