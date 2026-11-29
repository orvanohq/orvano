using Microsoft.EntityFrameworkCore.Migrations;

namespace Orvano.Infrastructure.Database;

/// <summary>
/// The second wall on project scoped platform tables (spec 0005): row level security with the <c>project_wall</c>
/// policy, comparing <c>project_id</c> to the transaction's <c>orvano.project_id</c>. No <c>FORCE</c>: the owner login
/// passes the wall to migrate and repair; the app login never owns a table.
/// </summary>
public static class ProjectWall
{
    /// <summary>The policy's name.</summary>
    public const string PolicyName = "project_wall";

    /// <summary>The two statements that turn the wall on for one table.</summary>
    public static IReadOnlyList<string> Statements(string schema, string table)
    {
        var target = $"{QuoteIdentifier(schema)}.{QuoteIdentifier(table)}";
        return
        [
            $"ALTER TABLE {target} ENABLE ROW LEVEL SECURITY;",
            $"CREATE POLICY {PolicyName} ON {target} USING (project_id = (SELECT core.current_project_id())) WITH CHECK (project_id = (SELECT core.current_project_id()));",
        ];
    }

    /// <summary>Turns the wall on for one table in a migration. The table also needs an index that leads with <c>project_id</c>.</summary>
    public static MigrationBuilder EnableProjectWall(this MigrationBuilder migrationBuilder, string schema, string table)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        foreach (var statement in Statements(schema, table))
        {
            migrationBuilder.Sql(statement);
        }

        return migrationBuilder;
    }

    internal static string QuoteIdentifier(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
