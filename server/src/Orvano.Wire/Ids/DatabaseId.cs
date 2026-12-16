using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace Orvano.Wire.Ids;

/// <summary>
/// The ID of a database in a project (spec 0094). Renders as <c>dbs_</c> followed by 26 characters. A project's <c>default</c>
/// database is never stored: its ID carries the project ID's own value (<see cref="DefaultOf"/>).
/// </summary>
[JsonConverter(typeof(OrvanoIdJsonConverter<DatabaseId>))]
public readonly record struct DatabaseId : IOrvanoId<DatabaseId>
{
    private DatabaseId(Guid value) => Value = value;

    /// <inheritdoc />
    public static string Prefix => "dbs";

    /// <inheritdoc />
    public static string Kind => "database";

    /// <inheritdoc />
    public static string KindWithArticle => "a database";

    /// <inheritdoc />
    public Guid Value { get; }

    /// <inheritdoc />
    public static DatabaseId New() => new(Guid.CreateVersion7());

    /// <inheritdoc />
    public static DatabaseId From(Guid value) => new(OrvanoId.RequireNonEmpty(value, Prefix));

    /// <inheritdoc />
    public static DatabaseId Parse(string s, IFormatProvider? provider) => OrvanoId.Parse<DatabaseId>(s);

    /// <inheritdoc />
    public static DatabaseId Parse(ReadOnlySpan<char> s, IFormatProvider? provider) => OrvanoId.Parse<DatabaseId>(s.ToString());

    /// <inheritdoc />
    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, out DatabaseId result) =>
        OrvanoId.TryParse(s, out result, out _);

    /// <inheritdoc />
    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, out DatabaseId result) =>
        OrvanoId.TryParse(s.ToString(), out result, out _);

    /// <summary>The ID of a project's <c>default</c> database: the project ID's own value under the <c>dbs</c> prefix.</summary>
    public static DatabaseId DefaultOf(ProjectId project) => new(project.Value);

    /// <summary>Whether this is the ID of <paramref name="project"/>'s <c>default</c> database.</summary>
    public bool IsDefaultOf(ProjectId project) => Value == project.Value;

    /// <summary>The text form, such as <c>dbs_01jf...</c>.</summary>
    public override string ToString() => OrvanoId.Format(Prefix, Value);
}
