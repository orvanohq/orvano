using System.Text.RegularExpressions;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// The names of one project's schemas and roles (spec 0005, "One project: schema and roles"; spec 0094, AC-12). Every
/// name is built only from the project and database IDs' text and checked before use; nothing a caller typed ever
/// becomes an identifier. A project's <c>default</c> database is the project schema <c>prj_&lt;s&gt;</c>; another
/// database is <c>prj_&lt;s&gt;_&lt;d&gt;</c>, <c>&lt;d&gt;</c> the database ID's 26 characters.
/// </summary>
public static partial class ProjectSchema
{
    /// <summary>
    /// The schema of one database of a project: <c>prj_&lt;s&gt;</c> for the project's <c>default</c> database,
    /// <c>prj_&lt;s&gt;_&lt;d&gt;</c> for any other.
    /// </summary>
    public static string SchemaName(ProjectId project, DatabaseId database) => Checked(Base(project, database));

    /// <summary>The role for migrations and callers that bypass permission rules, shared by every database of the project.</summary>
    public static string OwnerRole(ProjectId project) => Checked(project + "_owner");

    /// <summary>The role for callers that obey permission rules, shared by every database of the project.</summary>
    public static string ApiRole(ProjectId project) => Checked(project + "_api");

    /// <summary>
    /// The SQL console login of one database (spec 0039, spec 0094 AC-17): it can only read that database's own tables
    /// and can become no role, so SQL text Orvano did not write runs only on it.
    /// </summary>
    public static string SqlRole(ProjectId project, DatabaseId database) => Checked(Base(project, database) + "_sql");

    /// <summary>Quotes a checked project name as a Postgres identifier.</summary>
    public static string Quote(string name) => "\"" + Checked(name) + "\"";

    /// <summary>Whether a name is one of the six project schema or role shapes.</summary>
    public static bool IsProjectName(string name) => ValidName().IsMatch(name) && !SelfSuffixed(name);

    /// <summary>
    /// A Postgres regular expression matching every schema and role name of one project and of no other: the
    /// project's own 26 characters, anchored, for catalog lookups (never <c>LIKE</c>, where <c>_</c> is a wildcard).
    /// </summary>
    public static string CatalogPattern(ProjectId project) =>
        "^" + Checked(project.ToString()) + "(_[0-9a-hjkmnp-tv-z]{26}(_sql)?|_owner|_api|_sql)?$";

    private static string Base(ProjectId project, DatabaseId database) =>
        database.IsDefaultOf(project) ? project.ToString() : project + "_" + database.ToString()[(DatabaseId.Prefix.Length + 1)..];

    private static string Checked(string name) =>
        ValidName().IsMatch(name) && !SelfSuffixed(name)
            ? name
            : throw new ArgumentException("Not a valid project schema or role name.", nameof(name));

    // prj_<s>_<s>: a database whose ID equals the project's would alias the default database's schema.
    private static bool SelfSuffixed(string name) =>
        name.Length >= 57 && string.CompareOrdinal(name, 4, name, 31, 26) == 0;

    // The six shapes: prj_<s>, prj_<s>_<d>, prj_<s>_sql, prj_<s>_<d>_sql, prj_<s>_owner and prj_<s>_api.
    [GeneratedRegex("^prj_[0-9a-hjkmnp-tv-z]{26}(_[0-9a-hjkmnp-tv-z]{26}(_sql)?|_owner|_api|_sql)?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidName();
}
