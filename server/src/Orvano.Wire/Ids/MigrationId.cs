using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of a schema migration (spec 0028). Renders as <c>mig_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<MigrationId>))]
public readonly record struct MigrationId : IOrvanoId<MigrationId>
{
    private MigrationId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "mig";

    /// <inheritdoc />
    public static string Kind => "migration";

    /// <inheritdoc />
    public static string KindWithArticle => "a migration";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static MigrationId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static MigrationId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static MigrationId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<MigrationId>(s);

    /// <inheritdoc />
    public static MigrationId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<MigrationId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out MigrationId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out MigrationId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>mig_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
