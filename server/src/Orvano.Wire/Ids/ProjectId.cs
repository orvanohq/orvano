using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>A project: one app's backend, with its own schema and database roles. Renders as <c>prj_</c> followed by 26 characters.</summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<ProjectId>))]
public readonly record struct ProjectId : IOrvanoId<ProjectId>
{
    private ProjectId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "prj";

    /// <inheritdoc />
    public static string Kind => "project";

    /// <inheritdoc />
    public static string KindWithArticle => "a project";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static ProjectId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static ProjectId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static ProjectId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<ProjectId>(s);

    /// <inheritdoc />
    public static ProjectId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<ProjectId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out ProjectId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out ProjectId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The text form, such as <c>prj_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
