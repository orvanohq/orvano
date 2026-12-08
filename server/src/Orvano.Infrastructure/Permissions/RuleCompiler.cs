using System.Globalization;
using System.Text.RegularExpressions;

namespace Orvano.Infrastructure.Permissions;

/// <summary>
/// Compiles <see cref="PermissionRules"/> into Postgres row level security (spec 0030, "Compilation"): four fixed
/// permissive policies per table, named <c>orvano_read</c>, <c>orvano_create</c>, <c>orvano_update</c> and
/// <c>orvano_delete</c>, plus the owner guard trigger. Every literal comes from a parsed principal (a UUID or a format
/// checked label), and each is checked again here before it is written, so a policy can never hold caller text.
/// </summary>
public static partial class RuleCompiler
{
    /// <summary>The policy names, one per action, in the order they are created.</summary>
    public static IReadOnlyList<(PermissionAction Action, string Name)> Policies { get; } =
    [
        (PermissionAction.Read, "orvano_read"),
        (PermissionAction.Create, "orvano_create"),
        (PermissionAction.Update, "orvano_update"),
        (PermissionAction.Delete, "orvano_delete"),
    ];

    /// <summary>The owner guard trigger's name on every table with rules.</summary>
    public const string GuardTrigger = "orvano_owner_guard";

    private const string Uid = "(SELECT orvano_rls.uid())";
    private const string Labels = "(SELECT orvano_rls.labels())";

    /// <summary>
    /// The statements that make a table's policies equal <paramref name="rules"/>: drop all four, create one per allowed
    /// action, then create or replace the owner guard.
    /// </summary>
    /// <param name="table">The schema qualified, quoted table, such as <c>"prj_…"."posts"</c>.</param>
    /// <param name="role">The quoted role the policies apply to, the project's <c>api</c> role.</param>
    /// <param name="rules">The table's rules.</param>
    /// <param name="ownerColumn">The quoted owner column, <c>"owner_id"</c> for tables.</param>
    public static IReadOnlyList<string> Statements(string table, string role, PermissionRules rules, string ownerColumn = "\"owner_id\"")
    {
        ArgumentException.ThrowIfNullOrEmpty(table);
        ArgumentException.ThrowIfNullOrEmpty(role);
        ArgumentNullException.ThrowIfNull(rules);
        var statements = Policies.Select(p => $"DROP POLICY IF EXISTS \"{p.Name}\" ON {table}").ToList();

        var read = Expression(rules.Read, ownerColumn);
        if (read is not null)
        {
            statements.Add($"CREATE POLICY \"orvano_read\" ON {table} AS PERMISSIVE FOR SELECT TO {role} USING ({read})");
        }

        if (Expression(rules.Create, ownerColumn) is { } create)
        {
            statements.Add($"CREATE POLICY \"orvano_create\" ON {table} AS PERMISSIVE FOR INSERT TO {role} "
                + $"WITH CHECK (({create}) AND ({ownerColumn} IS NULL OR {ownerColumn} = {Uid}))");
        }

        if (read is not null && Expression(rules.Update, ownerColumn) is { } update)
        {
            statements.Add($"CREATE POLICY \"orvano_update\" ON {table} AS PERMISSIVE FOR UPDATE TO {role} "
                + $"USING (({update}) AND ({read})) WITH CHECK ({update})");
        }

        if (read is not null && Expression(rules.Delete, ownerColumn) is { } delete)
        {
            statements.Add($"CREATE POLICY \"orvano_delete\" ON {table} AS PERMISSIVE FOR DELETE TO {role} USING (({delete}) AND ({read}))");
        }

        statements.Add($"CREATE OR REPLACE TRIGGER \"{GuardTrigger}\" BEFORE UPDATE OF {ownerColumn} ON {table} "
            + "FOR EACH ROW EXECUTE FUNCTION orvano_rls.guard_owner()");
        return statements;
    }

    /// <summary>One list as an SQL boolean expression, or <see langword="null"/> when the list is empty (no policy).</summary>
    public static string? Expression(IReadOnlyList<Principal> principals, string ownerColumn = "\"owner_id\"")
    {
        ArgumentNullException.ThrowIfNull(principals);
        return principals.Count == 0 ? null : string.Join(" OR ", principals.Select(p => "(" + Of(p, ownerColumn) + ")"));
    }

    private static string Of(Principal principal, string ownerColumn) => principal.Kind switch
    {
        PrincipalKind.Any => "true",
        PrincipalKind.Guests => $"{Uid} IS NULL",
        PrincipalKind.Users => $"{Uid} IS NOT NULL",
        PrincipalKind.Owner => $"{ownerColumn} = {Uid}",
        PrincipalKind.User => $"{Uid} = '{UuidLiteral(principal.User!.Value.Value)}'::uuid",
        PrincipalKind.Label => $"{Labels} @> ARRAY['{LabelLiteral(principal.Label!)}']::text[]",
        _ => throw new InvalidOperationException($"Unknown principal kind {principal.Kind}."),
    };

    private static string UuidLiteral(Guid value) => value.ToString("D", CultureInfo.InvariantCulture);

    private static string LabelLiteral(string label) =>
        SafeLabel().IsMatch(label) ? label : throw new InvalidOperationException("A label that breaks the format reached the rule compiler.");

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,35}\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex SafeLabel();
}
