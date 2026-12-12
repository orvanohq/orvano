using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of an approval (spec 0061): an agent's request that a person approve a change. Renders as <c>apr_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<ApprovalId>))]
public readonly record struct ApprovalId : IOrvanoId<ApprovalId>
{
    private ApprovalId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "apr";

    /// <inheritdoc />
    public static string Kind => "approval";

    /// <inheritdoc />
    public static string KindWithArticle => "an approval";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static ApprovalId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static ApprovalId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static ApprovalId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<ApprovalId>(s);

    /// <inheritdoc />
    public static ApprovalId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<ApprovalId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out ApprovalId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out ApprovalId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>apr_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
