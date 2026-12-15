using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of a backup run (spec 0092). Renders as <c>bkp_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<BackupId>))]
public readonly record struct BackupId : IOrvanoId<BackupId>
{
    private BackupId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "bkp";

    /// <inheritdoc />
    public static string Kind => "backup";

    /// <inheritdoc />
    public static string KindWithArticle => "a backup";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static BackupId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static BackupId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static BackupId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<BackupId>(s);

    /// <inheritdoc />
    public static BackupId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<BackupId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out BackupId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out BackupId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>bkp_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
