using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>One row of the audit log. Renders as <c>aud_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<AuditEventId>))]
public readonly record struct AuditEventId : IOrvanoId<AuditEventId>
{
    private AuditEventId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "aud";

    /// <inheritdoc />
    public static string Kind => "audit event";

    /// <inheritdoc />
    public static string KindWithArticle => "an audit event";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static AuditEventId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static AuditEventId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static AuditEventId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<AuditEventId>(s);

    /// <inheritdoc />
    public static AuditEventId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<AuditEventId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out AuditEventId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out AuditEventId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>aud_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
