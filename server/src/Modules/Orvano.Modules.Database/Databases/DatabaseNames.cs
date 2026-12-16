using System.Text.RegularExpressions;

namespace Orvano.Modules.Database.Databases;

/// <summary>
/// The name rules of a database (spec 0094, AC-2): 1 to 32 characters, a lowercase letter then lowercase letters,
/// digits and underscores, fixed at creation. <c>default</c> is the built in database's; every literal segment a route
/// puts where a database name goes, and the <c>orvano_</c> and <c>pg_</c> prefixes, are reserved.
/// <c>db_meta.databases</c> checks the same list (<see cref="Persistence.DbMetaDbContext.NameCheck"/>).
/// </summary>
internal static partial class DatabaseNames
{
    /// <summary>The built in database every project has.</summary>
    public const string Default = "default";

    /// <summary>The path parameter's description, shared by every per database endpoint.</summary>
    public const string PathDescription = "The database's name. Every project has the database default; other names come from creating a database.";

    /// <summary>The reserved names besides <c>default</c>: the route literals that sit where a database name goes.</summary>
    public static IReadOnlyList<string> Reserved { get; } = ["databases", "backups", "restores", "tables", "migrations", "schema", "transactions", "types", "sql"];

    /// <summary>Whether a text follows the name grammar, reserved or not.</summary>
    public static bool IsName(string? name) => name is not null && Grammar().IsMatch(name);

    /// <summary>Whether a name is reserved: a route literal or a reserved prefix (<c>default</c> is not: it exists).</summary>
    public static bool IsReserved(string name) =>
        Reserved.Contains(name, StringComparer.Ordinal) || name.StartsWith("orvano_", StringComparison.Ordinal) || name.StartsWith("pg_", StringComparison.Ordinal);

    [GeneratedRegex(@"\A[a-z][a-z0-9_]{0,31}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Grammar();
}
