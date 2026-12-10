using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>The ID of a stored file (spec 0041). Renders as <c>fil_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<FileId>))]
public readonly record struct FileId : IOrvanoId<FileId>
{
    private FileId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "fil";

    /// <inheritdoc />
    public static string Kind => "file";

    /// <inheritdoc />
    public static string KindWithArticle => "a file";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static FileId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static FileId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static FileId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<FileId>(s);

    /// <inheritdoc />
    public static FileId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<FileId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out FileId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out FileId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>fil_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
