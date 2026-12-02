using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>An invitation to join the organization with a role (spec 0011). Renders as <c>inv_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<InvitationId>))]
public readonly record struct InvitationId : IOrvanoId<InvitationId>
{
    private InvitationId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "inv";

    /// <inheritdoc />
    public static string Kind => "invitation";

    /// <inheritdoc />
    public static string KindWithArticle => "an invitation";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static InvitationId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static InvitationId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static InvitationId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<InvitationId>(s);

    /// <inheritdoc />
    public static InvitationId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<InvitationId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out InvitationId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out InvitationId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>inv_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
