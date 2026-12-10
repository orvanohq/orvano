using System.Text.RegularExpressions;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// The names of one project's schema and roles (spec 0005, "One project: schema and roles"). Every name is built only
/// from the project ID's text and checked before use; nothing a caller typed ever becomes an identifier.
/// </summary>
public static partial class ProjectSchema
{
    /// <summary>The project's schema: the project ID's own text, <c>prj_&lt;suffix&gt;</c>.</summary>
    public static string SchemaName(ProjectId project) => Checked(project.ToString());

    /// <summary>The role for migrations and callers that bypass permission rules.</summary>
    public static string OwnerRole(ProjectId project) => Checked(project + "_owner");

    /// <summary>The role for callers that obey permission rules.</summary>
    public static string ApiRole(ProjectId project) => Checked(project + "_api");

    /// <summary>
    /// The project's SQL console login (spec 0039): it can only read the project's own tables and can become no role,
    /// so SQL text Orvano did not write runs only on it.
    /// </summary>
    public static string SqlRole(ProjectId project) => Checked(project + "_sql");

    /// <summary>Quotes a checked project name as a Postgres identifier.</summary>
    public static string Quote(string name) => "\"" + Checked(name) + "\"";

    /// <summary>Whether a name is a project schema or role name.</summary>
    public static bool IsProjectName(string name) => ValidName().IsMatch(name);

    private static string Checked(string name) =>
        ValidName().IsMatch(name)
            ? name
            : throw new ArgumentException("Not a valid project schema or role name.", nameof(name));

    [GeneratedRegex("^prj_[0-9a-hjkmnp-tv-z]{26}(_owner|_api|_sql)?$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidName();
}
