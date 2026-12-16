using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Projects.Provisioning;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.SqlTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The project's SQL login in the catalog (spec 0039): its shape, rights, settings and policy, its drop with the project,
/// the startup repair of every part, and its lazily set password (AC-1, AC-2, AC-4, AC-5, AC-14).
/// </summary>
public sealed class SqlLoginCatalogTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Every fact of AC-1 and AC-2 as one line each, so a failure names what differs.</summary>
    private static async Task<List<string>> ShapeAsync(string superuser, string project)
    {
        var role = $"{project}_sql";
        var sql = $$"""
            WITH r AS (SELECT * FROM pg_roles WHERE rolname = '{{role}}')
            SELECT 'attributes ' || concat_ws(' ', rolcanlogin, rolinherit, rolsuper, rolcreatedb, rolcreaterole, rolreplication, rolbypassrls, rolconnlimit, rolvaliduntil = 'infinity') FROM r
            UNION ALL SELECT 'member of ' || count(*) FROM pg_auth_members a, r WHERE a.member = r.oid
            UNION ALL SELECT 'held by ' || coalesce(string_agg(m.rolname || ' admin=' || a.admin_option || ' inherit=' || a.inherit_option || ' set=' || a.set_option, ', '), 'nobody')
                FROM pg_auth_members a JOIN pg_roles m ON m.oid = a.member, r WHERE a.roleid = r.oid
            UNION ALL SELECT 'settings ' || array_to_string(ARRAY(SELECT unnest(setconfig) ORDER BY 1), ' | ') FROM pg_db_role_setting s, r WHERE s.setrole = r.oid AND s.setdatabase = 0
            UNION ALL SELECT 'database ' || concat_ws(' ', has_database_privilege('{{role}}', current_database(), 'CONNECT'), has_database_privilege('{{role}}', current_database(), 'CREATE'), has_database_privilege('{{role}}', current_database(), 'TEMP'))
            UNION ALL SELECT 'schema ' || concat_ws(' ', has_schema_privilege('{{role}}', '{{project}}', 'USAGE'), has_schema_privilege('{{role}}', '{{project}}', 'CREATE'), has_schema_privilege('{{role}}', 'public', 'USAGE'), has_schema_privilege('{{role}}', 'public', 'CREATE'))
            UNION ALL SELECT 'table ' || c.relname || ' ' || concat_ws(' ', has_table_privilege('{{role}}', c.oid, 'SELECT'), has_table_privilege('{{role}}', c.oid, 'INSERT'), has_table_privilege('{{role}}', c.oid, 'UPDATE'), has_table_privilege('{{role}}', c.oid, 'DELETE'), has_table_privilege('{{role}}', c.oid, 'TRUNCATE'), has_table_privilege('{{role}}', c.oid, 'REFERENCES'), has_table_privilege('{{role}}', c.oid, 'TRIGGER'))
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = '{{project}}' AND c.relkind IN ('r', 'p')
            UNION ALL SELECT 'sequence ' || c.relname || ' ' || has_sequence_privilege('{{role}}', c.oid, 'USAGE,SELECT,UPDATE')
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = '{{project}}' AND c.relkind = 'S'
            UNION ALL SELECT 'granted functions ' || count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace, aclexplode(coalesce(p.proacl, '{}')) a, r WHERE n.nspname = '{{project}}' AND a.grantee = r.oid
            UNION ALL SELECT 'owns ' || ((SELECT count(*) FROM pg_class c, r WHERE c.relowner = r.oid) + (SELECT count(*) FROM pg_namespace s, r WHERE s.nspowner = r.oid) + (SELECT count(*) FROM pg_proc p, r WHERE p.proowner = r.oid))
            UNION ALL SELECT 'default acls ' || count(*) FROM pg_default_acl d, r WHERE d.defaclrole = r.oid
            UNION ALL SELECT 'policy ' || c.relname || ' ' || coalesce((SELECT concat_ws(' ', p.cmd, p.permissive, array_to_string(p.roles, ','), p.qual, p.with_check IS NULL)
                FROM pg_policies p WHERE p.schemaname = '{{project}}' AND p.tablename = c.relname AND p.policyname = 'orvano_console_read'), 'missing')
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = '{{project}}' AND c.relkind IN ('r', 'p')
            """;
        return [.. (await ColumnAsync(superuser, sql, Cancel)).Order(StringComparer.Ordinal)];
    }

    private static List<string> Expected(string project, string ownerLogin, params string[] tables)
    {
        var role = $"{project}_sql";
        var settings = string.Join(" | ", ProjectSqlLogin.ExpectedSettings(ProjectId.Parse(project, null), DatabaseId.DefaultOf(ProjectId.Parse(project, null))).Order(StringComparer.Ordinal));
        List<string> lines =
        [
            "attributes t f f f f f f 2 t",
            "member of 0",
            $"held by {ownerLogin} admin=true inherit=false set=false",
            $"settings {settings}",
            "database t f f",
            "schema t f f f",
            "granted functions 0",
            "owns 0",
            "default acls 0",
        ];
        foreach (var table in tables)
        {
            lines.Add($"table {table} t f f f f f f");
            lines.Add($"policy {table} SELECT PERMISSIVE {role} true t");
        }

        return [.. lines.Order(StringComparer.Ordinal)];
    }

    private static string OwnerLogin(string owner) => new Npgsql.NpgsqlConnectionStringBuilder(owner).Username!;

    [Fact]
    public async Task Every_project_has_a_sql_login_that_holds_select_on_its_tables_and_nothing_else() // covers: AC-1, AC-2
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "a");
        await client.MigrateAsync(admin, project, CreateTable("authors"), AddColumn("authors", "name", "text"));

        Assert.Equal(Expected(project, OwnerLogin(owner), "authors", "notes"), await ShapeAsync(postgres.SuperuserFor(owner), project));

        // The app login can become the owner and api roles, never the SQL login.
        var app = host.Services.GetRequiredService<DatabaseLogins>().AppUser;
        Assert.Equal(0L, await ScalarAsync<long>(postgres.SuperuserFor(owner),
            "SELECT count(*) FROM pg_auth_members a JOIN pg_roles r ON r.oid = a.roleid JOIN pg_roles m ON m.oid = a.member WHERE r.rolname = $1 AND m.rolname = $2",
            Cancel, $"{project}_sql", app));
    }

    [Fact]
    public async Task Deleting_the_project_drops_its_sql_login() // covers: AC-4
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "a");
        await client.RunSqlAsync(admin, project, "SELECT 1");

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);

        Assert.Equal(0L, await ScalarAsync<long>(postgres.SuperuserFor(owner), "SELECT count(*) FROM pg_roles WHERE rolname LIKE $1", Cancel, $"{project}%"));
    }

    [Fact]
    public async Task The_startup_repair_puts_back_every_part_of_a_damaged_login() // covers: AC-5
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "a");
        var (other, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["owner"]), "Other");
        var superuser = postgres.SuperuserFor(owner);
        var role = $"\"{project}_sql\"";
        var schema = $"\"{project}\"";
        var database = new Npgsql.NpgsqlConnectionStringBuilder(owner).Database;

        // A membership is granted by the owner login, as anything Orvano could have done; a superuser's grant the owner
        // login cannot revoke stops the repair with a message instead.
        await ExecuteAsync(owner, $"GRANT \"{other}_api\" TO {role}", Cancel);
        await ExecuteAsync(owner, $"GRANT {role} TO \"{project}_api\"", Cancel);
        foreach (var damage in new[]
                 {
                     $"GRANT INSERT, TRUNCATE ON {schema}.notes TO {role}",
                     $"CREATE SEQUENCE {schema}.extra",
                     $"ALTER SEQUENCE {schema}.extra OWNER TO \"{project}_owner\"",
                     $"GRANT USAGE ON SEQUENCE {schema}.extra TO {role}",
                     $"GRANT CREATE ON SCHEMA {schema} TO {role}",
                     $"GRANT TEMP ON DATABASE \"{database}\" TO {role}",
                     $"ALTER POLICY orvano_console_read ON {schema}.notes TO PUBLIC USING (false)",
                     $"ALTER ROLE {role} RESET statement_timeout",
                     $"ALTER ROLE {role} SET work_mem = '1GB'",
                     $"ALTER ROLE {role} CONNECTION LIMIT 50 INHERIT",
                 })
        {
            await ExecuteAsync(superuser, damage, Cancel);
        }

        await RepairAsync(host);
        Assert.Equal(Expected(project, OwnerLogin(owner), "notes"), (await ShapeAsync(superuser, project)).Where(l => !l.StartsWith("sequence", StringComparison.Ordinal)));
        Assert.Equal(["sequence extra false"], (await ShapeAsync(superuser, project)).Where(l => l.StartsWith("sequence", StringComparison.Ordinal)));

        // A dropped policy, a restrictive one, and a dropped role come back too.
        await ExecuteAsync(superuser, $"DROP POLICY orvano_console_read ON {schema}.notes", Cancel);
        await RepairAsync(host);
        Assert.Equal(Expected(project, OwnerLogin(owner), "notes"), (await ShapeAsync(superuser, project)).Where(l => !l.StartsWith("sequence", StringComparison.Ordinal)));

        await ExecuteAsync(superuser, $"DROP POLICY orvano_console_read ON {schema}.notes", Cancel);
        await ExecuteAsync(superuser, $"CREATE POLICY orvano_console_read ON {schema}.notes AS RESTRICTIVE FOR SELECT TO {role} USING (true)", Cancel);
        await RepairAsync(host);
        Assert.Contains($"policy notes SELECT PERMISSIVE {project}_sql true t", await ShapeAsync(superuser, project));

        await ExecuteAsync(superuser, $"DROP OWNED BY {role}", Cancel);
        await ExecuteAsync(superuser, $"DROP ROLE {role}", Cancel);
        await RepairAsync(host);
        Assert.Equal(Expected(project, OwnerLogin(owner), "notes"), (await ShapeAsync(superuser, project)).Where(l => !l.StartsWith("sequence", StringComparison.Ordinal)));
        Assert.Equal([["a"]], RowsOf(await client.RunSqlAsync(admin, project, "SELECT title FROM notes")));
    }

    [Fact]
    public async Task The_password_is_set_on_first_use_and_again_after_it_changes() // covers: AC-14
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "a");
        var superuser = postgres.SuperuserFor(owner);

        Assert.Null(await ScalarAsync<string>(superuser, "SELECT rolpassword FROM pg_authid WHERE rolname = $1", Cancel, $"{project}_sql"));
        Assert.Equal([["a"]], RowsOf(await client.RunSqlAsync(admin, project, "SELECT title FROM notes")));
        var first = await ScalarAsync<string>(superuser, "SELECT rolpassword FROM pg_authid WHERE rolname = $1", Cancel, $"{project}_sql");
        Assert.StartsWith("SCRAM-SHA-256$4096:", first, StringComparison.Ordinal);

        await ExecuteAsync(superuser, $"ALTER ROLE \"{project}_sql\" PASSWORD 'something else'", Cancel);
        Assert.Equal([["a"]], RowsOf(await client.RunSqlAsync(admin, project, "SELECT title FROM notes")));
        Assert.NotEqual(first, await ScalarAsync<string>(superuser, "SELECT rolpassword FROM pg_authid WHERE rolname = $1", Cancel, $"{project}_sql"));

        // Two first runs at once on a fresh project both set the password, one after the other, and both run.
        var fresh = await client.NotesWithRowsAsync(admin, "b");
        var together = await Task.WhenAll(client.RunSqlAsync(admin, fresh, "SELECT title FROM notes"), client.RunSqlAsync(admin, fresh, "SELECT title FROM notes"));
        Assert.All(together, result => Assert.Equal([["b"]], RowsOf(result)));

        // The login is gone: unavailable, no audit row.
        await ExecuteAsync(superuser, $"DROP OWNED BY \"{project}_sql\"", Cancel);
        await ExecuteAsync(superuser, $"DROP ROLE \"{project}_sql\"", Cancel);
        await client.SqlProblemAsync(admin, project, "SELECT 1", HttpStatusCode.ServiceUnavailable, "db.sql_unavailable");
        Assert.Equal(2, (await SqlAuditsAsync(owner, project)).Count);
    }

    private static async Task RepairAsync(OrvanoAppFactory host)
    {
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ProjectProvisioner>().RepairAllAsync(Cancel);
    }
}
