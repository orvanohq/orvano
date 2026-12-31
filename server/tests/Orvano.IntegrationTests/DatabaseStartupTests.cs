using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The database startup steps on an owner that is not a superuser: the app login, running twice, two hosts at once,
/// a restore onto a fresh Postgres, and secrets kept out of every log line (spec 0005, AC-6, AC-7, AC-8, AC-15, AC-16).
/// Each test starts from its own empty database.
/// </summary>
public sealed class DatabaseStartupTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly Dictionary<string, string> DebugLogs = new()
    {
        ["Logging:LogLevel:Default"] = "Debug",
        ["Logging:LogLevel:Npgsql"] = "Debug",
        ["Logging:LogLevel:Microsoft.EntityFrameworkCore"] = "Debug",
    };

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Startup_creates_a_plain_app_login_and_the_app_uses_it()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await new OrvanoAppFactory(owner).StartAsync(Cancel);
        var appUser = factory.Services.GetRequiredService<DatabaseLogins>().AppUser;

        Assert.Equal(new NpgsqlConnectionStringBuilder(owner).Username + "_app", appUser);
        Assert.Equal(["t|f|f|f|f|f|f"], await ColumnAsync(owner,
            "SELECT concat_ws('|', rolcanlogin, rolinherit, rolsuper, rolcreaterole, rolcreatedb, rolreplication, rolbypassrls) FROM pg_roles WHERE rolname = $1",
            Cancel, appUser));

        await using var command = factory.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand("SELECT current_user");
        Assert.Equal(appUser, await command.ExecuteScalarAsync(Cancel));

        // The owner is a plain login (AC-7): the whole startup ran without a superuser.
        Assert.Equal("false|true", await ScalarAsync<string>(owner, "SELECT rolsuper || '|' || rolcreaterole FROM pg_roles WHERE rolname = current_user", Cancel));
    }

    [Fact]
    public async Task The_first_start_on_an_empty_database_logs_no_error_here_or_in_postgres()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var since = DateTime.UtcNow;

        await using (var first = await new OrvanoAppFactory(owner).StartAsync(Cancel))
        {
            Assert.Empty(first.Logs.Entries.Where(e => e.Level >= LogLevel.Error).Select(e => e.Message));
        }

        // Every schema has its history, written by EF Core as before (spec 0104, AC-10).
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_namespace n WHERE n.nspname IN ('core', 'auth', 'db_meta') AND to_regclass(n.nspname || '.__ef_migrations_history') IS NULL", Cancel));
        var (stdout, stderr) = await postgres.Container.GetLogsAsync(since, ct: Cancel);
        Assert.DoesNotContain("ERROR:", stdout + stderr, StringComparison.Ordinal);

        // A start that stopped between the empty history table and the migration begins again.
        var stopped = await postgres.CreateDatabaseAsync();
        await ExecuteAsync(stopped, """
            CREATE SCHEMA core;
            CREATE TABLE core.__ef_migrations_history (migration_id character varying(150) NOT NULL, product_version character varying(32) NOT NULL,
              CONSTRAINT pk___ef_migrations_history PRIMARY KEY (migration_id));
            """, Cancel);
        await using var again = await new OrvanoAppFactory(stopped).StartAsync(Cancel);
        Assert.Empty(again.Logs.Entries.Where(e => e.Level >= LogLevel.Error).Select(e => e.Message));
    }

    [Fact]
    public async Task The_app_login_has_only_the_rights_it_needs_and_the_database_is_hardened()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await new OrvanoAppFactory(owner).StartAsync(Cancel);
        var appUser = factory.Services.GetRequiredService<DatabaseLogins>().AppUser;
        var database = new NpgsqlConnectionStringBuilder(owner).Database!;

        Assert.Equal(
            [
                "ai.agent_tokens:DELETE,INSERT,SELECT,UPDATE", "ai.approvals:DELETE,INSERT,SELECT,UPDATE",
                "ai.oauth_clients:DELETE,INSERT,SELECT,UPDATE", "ai.oauth_codes:DELETE,INSERT,SELECT,UPDATE", "ai.oauth_requests:DELETE,INSERT,SELECT,UPDATE",
                "auth.account_password_resets:DELETE,INSERT,SELECT,UPDATE", "auth.account_sessions:DELETE,INSERT,SELECT,UPDATE", "auth.accounts:DELETE,INSERT,SELECT,UPDATE", "auth.cli_logins:DELETE,INSERT,SELECT,UPDATE", "auth.email_tokens:DELETE,INSERT,SELECT,UPDATE", "auth.instance:DELETE,INSERT,SELECT,UPDATE", "auth.invitations:DELETE,INSERT,SELECT,UPDATE", "auth.oauth_flows:DELETE,INSERT,SELECT,UPDATE", "auth.oauth_providers:DELETE,INSERT,SELECT,UPDATE", "auth.security_settings:DELETE,INSERT,SELECT,UPDATE", "auth.sign_in_failures:DELETE,INSERT,SELECT,UPDATE", "auth.sign_in_methods:DELETE,INSERT,SELECT,UPDATE", "auth.sign_in_tokens:DELETE,INSERT,SELECT,UPDATE", "auth.signing_keys:DELETE,INSERT,SELECT,UPDATE", "auth.used_id_tokens:DELETE,INSERT,SELECT,UPDATE", "auth.user_identities:DELETE,INSERT,SELECT,UPDATE", "auth.user_sessions:DELETE,INSERT,SELECT,UPDATE", "auth.user_sign_in_failures:DELETE,INSERT,SELECT,UPDATE", "auth.users:DELETE,INSERT,SELECT,UPDATE",
                "backups.restores:DELETE,INSERT,SELECT,UPDATE", "backups.run_projects:DELETE,INSERT,SELECT,UPDATE", "backups.runs:DELETE,INSERT,SELECT,UPDATE",
                "core.audit_events:INSERT,SELECT", "core.data_keys:DELETE,INSERT,SELECT,UPDATE", "core.dead_events:DELETE,INSERT,SELECT,UPDATE", "core.event_cursors:DELETE,INSERT,SELECT,UPDATE",
                "core.event_log_state:SELECT", "core.events:SELECT", "core.idempotency_keys:DELETE,INSERT,SELECT,UPDATE",
                "core.jobs:DELETE,INSERT,SELECT,UPDATE", "core.outbox_events:INSERT", "core.schedules:DELETE,INSERT,SELECT,UPDATE",
                "db_meta.databases:DELETE,INSERT,SELECT,UPDATE", "db_meta.migrations:DELETE,INSERT,SELECT,UPDATE", "db_meta.schemas:DELETE,INSERT,SELECT,UPDATE",
                "email.account_messages:DELETE,INSERT,SELECT,UPDATE", "email.auth_templates:DELETE,INSERT,SELECT,UPDATE", "email.messages:DELETE,INSERT,SELECT,UPDATE", "email.project_smtp_settings:DELETE,INSERT,SELECT,UPDATE", "email.sends:DELETE,INSERT,SELECT,UPDATE", "email.smtp_settings:DELETE,INSERT,SELECT,UPDATE", "email.templates:DELETE,INSERT,SELECT,UPDATE", "email.topic_subscriptions:DELETE,INSERT,SELECT,UPDATE", "email.topics:DELETE,INSERT,SELECT,UPDATE",
                "functions.build_logs:DELETE,INSERT,SELECT,UPDATE", "functions.builds:DELETE,INSERT,SELECT,UPDATE", "functions.deployments:DELETE,INSERT,SELECT,UPDATE",
                "functions.functions:DELETE,INSERT,SELECT,UPDATE", "functions.github_links:DELETE,INSERT,SELECT,UPDATE", "functions.runs:DELETE,INSERT,SELECT,UPDATE", "functions.secrets:DELETE,INSERT,SELECT,UPDATE", "functions.trigger_firings:DELETE,INSERT,SELECT,UPDATE", "functions.triggers:DELETE,INSERT,SELECT,UPDATE",
                "github.app:DELETE,INSERT,SELECT,UPDATE", "github.deliveries:DELETE,INSERT,SELECT,UPDATE", "github.manifest_flows:DELETE,INSERT,SELECT,UPDATE",
                "logs.entries:DELETE,INSERT,SELECT",
                "projects.api_keys:DELETE,INSERT,SELECT,UPDATE", "projects.members:DELETE,INSERT,SELECT,UPDATE", "projects.organizations:DELETE,INSERT,SELECT,UPDATE", "projects.platforms:DELETE,INSERT,SELECT,UPDATE",
                "projects.projects:DELETE,INSERT,SELECT,UPDATE", "realtime.room_rules:DELETE,INSERT,SELECT,UPDATE",
                "sites.aliases:DELETE,INSERT,SELECT,UPDATE", "sites.blobs:DELETE,INSERT,SELECT,UPDATE", "sites.build_logs:DELETE,INSERT,SELECT,UPDATE", "sites.deployment_files:DELETE,INSERT,SELECT,UPDATE", "sites.deployments:DELETE,INSERT,SELECT,UPDATE", "sites.domains:DELETE,INSERT,SELECT,UPDATE", "sites.github_links:DELETE,INSERT,SELECT,UPDATE", "sites.sites:DELETE,INSERT,SELECT,UPDATE",
                "storage.buckets:DELETE,INSERT,SELECT,UPDATE", "storage.files:DELETE,INSERT,SELECT,UPDATE",
                "storage.store_identity:INSERT,SELECT", "storage.uploads:DELETE,INSERT,SELECT,UPDATE",
                "usage.gauges:DELETE,INSERT,SELECT,UPDATE", "usage.hours:DELETE,INSERT,SELECT,UPDATE",
                "webhooks.attempts:DELETE,INSERT,SELECT,UPDATE", "webhooks.endpoints:DELETE,INSERT,SELECT,UPDATE", "webhooks.messages:DELETE,INSERT,SELECT,UPDATE",
            ],
            await ColumnAsync(owner, """
                SELECT table_schema || '.' || table_name || ':' || string_agg(privilege_type, ',' ORDER BY privilege_type)
                FROM information_schema.role_table_grants WHERE grantee = $1 GROUP BY table_schema, table_name ORDER BY 1
                """, Cancel, appUser));
        Assert.False(await ScalarAsync<bool>(owner, "SELECT has_database_privilege('public', $1, 'CONNECT')", Cancel, database));
        Assert.False(await ScalarAsync<bool>(owner, "SELECT has_schema_privilege('public', 'public', 'USAGE')", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_class c JOIN pg_roles r ON r.oid = c.relowner WHERE r.rolname = $1", Cancel, appUser));
    }

    [Fact]
    public async Task Running_startup_again_changes_nothing_and_sends_no_password()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using (var first = await new OrvanoAppFactory(owner).StartAsync(Cancel))
        {
            var organization = await SeedOrganizationAsync(owner, Cancel);
            await CreatedProjectAsync(first.Services, organization, "Steady", Cancel);
        }

        var before = await SnapshotAsync(owner);
        await using var second = await new OrvanoAppFactory(owner, settings: DebugLogs).StartAsync(Cancel);

        Assert.Equal(before, await SnapshotAsync(owner));
        Assert.DoesNotContain("ALTER ROLE", second.Logs.AllText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PASSWORD", second.Logs.AllText, StringComparison.Ordinal);
        Assert.DoesNotContain(second.Logs.Entries, e => e.Message.StartsWith("Set the password", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Two_hosts_starting_at_the_same_moment_do_not_collide()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var one = new OrvanoAppFactory(owner);
        await using var two = new OrvanoAppFactory(owner);

        await Task.WhenAll(Task.Run(() => one.StartAsync(Cancel), Cancel), Task.Run(() => two.StartAsync(Cancel), Cancel));

        var appUser = one.Services.GetRequiredService<DatabaseLogins>().AppUser;
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_roles WHERE rolname = $1", Cancel, appUser));
        // Each of core's migrations is applied once: only the baseline today, more from the first beta on (spec 0102).
        await using var scope = one.Services.CreateAsyncScope();
        var known = scope.ServiceProvider.GetRequiredService<CoreDbContext>().Database.GetMigrations().LongCount();
        Assert.Equal(known, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.__ef_migrations_history", Cancel));
    }

    [Fact]
    public async Task No_log_line_holds_the_derived_password_or_its_verifier()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await new OrvanoAppFactory(owner, settings: DebugLogs).StartAsync(Cancel);
        var logins = factory.Services.GetRequiredService<DatabaseLogins>();
        var logs = factory.Logs.AllText;

        Assert.Contains(factory.Logs.Entries, e => e.Message == $"Created the app login {logins.AppUser}");
        Assert.Contains("Npgsql", logs, StringComparison.Ordinal); // Npgsql's Debug command log was on.
        Assert.DoesNotContain(logins.AppPassword, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(logins.OwnerPassword, logs, StringComparison.Ordinal);
        Assert.DoesNotContain("SCRAM-SHA-256$", logs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_changed_app_password_is_reset_with_a_verifier_on_the_next_start()
    {
        var owner = await postgres.CreateDatabaseAsync();
        string appUser;
        await using (var first = await new OrvanoAppFactory(owner).StartAsync(Cancel))
        {
            appUser = first.Services.GetRequiredService<DatabaseLogins>().AppUser;
        }

        NpgsqlConnection.ClearAllPools();
        await ExecuteAsync(postgres.SuperuserFor(owner), $"ALTER ROLE {appUser} PASSWORD 'someone-changed-it'", Cancel);

        await using var second = await new OrvanoAppFactory(owner, settings: DebugLogs).StartAsync(Cancel);

        Assert.Contains(second.Logs.Entries, e => e.Message == $"Set the password of the app login {appUser}");
        Assert.DoesNotContain("SCRAM-SHA-256$", second.Logs.AllText, StringComparison.Ordinal);
        Assert.StartsWith("SCRAM-SHA-256$4096:", await ScalarAsync<string>(postgres.SuperuserFor(owner), "SELECT rolpassword FROM pg_authid WHERE rolname = $1", Cancel, appUser));
    }

    [Fact]
    public async Task After_a_restore_without_roles_startup_rebuilds_them_and_tenant_transactions_work()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var ownerUser = new NpgsqlConnectionStringBuilder(owner).Username!;
        Wire.Ids.ProjectId project;
        string appUser;
        await using (var first = await new OrvanoAppFactory(owner).StartAsync(Cancel))
        {
            appUser = first.Services.GetRequiredService<DatabaseLogins>().AppUser;
            var organization = await SeedOrganizationAsync(owner, Cancel);
            project = await CreatedProjectAsync(first.Services, organization, "Restored", Cancel);
            await using var tx = await TenantDatabaseOf(first.Services).BeginAsync(project, DatabaseId.DefaultOf(project), TenantAccess.Bypass, null, Cancel);
            await using (var create = new NpgsqlCommand("CREATE TABLE notes (body text); INSERT INTO notes VALUES ('kept')", tx.Connection, tx.Transaction))
            {
                await create.ExecuteNonQueryAsync(Cancel);
            }

            await tx.CommitAsync(Cancel);
        }

        var roles = await SnapshotRolesAsync(owner, project);

        // A dump carries no roles: what a restore with --no-owner onto a fresh Postgres leaves behind.
        NpgsqlConnection.ClearAllPools();
        var superuser = postgres.SuperuserFor(owner);

        // Nor what startup granted on Postgres's own functions, which only its grantor, the owner login, takes back (spec 0101, AC-2).
        await ExecuteAsync(owner, $"""
            DO $$ DECLARE shared regprocedure; BEGIN
              FOR shared IN SELECT p.oid FROM pg_proc p WHERE {ProjectSqlLogin.ReservedFunctions} LOOP
                EXECUTE format('REVOKE EXECUTE ON FUNCTION %s FROM {appUser}', shared);
              END LOOP; END $$
            """, Cancel);
        foreach (var role in new[] { ProjectSchema.OwnerRole(project), ProjectSchema.ApiRole(project), ProjectSchema.SqlRole(project, DatabaseId.DefaultOf(project)), appUser })
        {
            await ExecuteAsync(superuser, $"REASSIGN OWNED BY {role} TO {ownerUser}", Cancel);
            await ExecuteAsync(superuser, $"DROP OWNED BY {role}", Cancel);
            await ExecuteAsync(superuser, $"DROP ROLE {role}", Cancel);
        }

        await using var second = await new OrvanoAppFactory(owner).StartAsync(Cancel);

        Assert.Equal(roles, await SnapshotRolesAsync(owner, project));
        Assert.Equal(ProjectSchema.OwnerRole(project), await ScalarAsync<string>(owner,
            "SELECT tableowner FROM pg_tables WHERE schemaname = $1 AND tablename = 'notes'", Cancel, ProjectSchema.SchemaName(project, DatabaseId.DefaultOf(project))));

        await using var check = await TenantDatabaseOf(second.Services).BeginAsync(project, DatabaseId.DefaultOf(project), TenantAccess.Bypass, null, Cancel);
        await using var read = new NpgsqlCommand("SELECT body FROM notes", check.Connection, check.Transaction);
        Assert.Equal("kept", await read.ExecuteScalarAsync(Cancel));
    }

    // Roles, memberships and every ACL the startup steps manage.
    private static async Task<string> SnapshotAsync(string owner) => string.Join(Environment.NewLine,
        await ColumnAsync(owner, """
            SELECT 'role ' || rolname || ' ' || concat_ws(',', rolcanlogin, rolinherit, rolsuper, rolcreaterole, rolcreatedb, rolbypassrls) FROM pg_roles WHERE rolname LIKE '%\_app' OR rolname LIKE 'prj\_%'
            UNION ALL SELECT 'member ' || r.rolname || ' in ' || g.rolname || ' ' || m.inherit_option || ',' || m.set_option || ',' || m.admin_option
              FROM pg_auth_members m JOIN pg_roles r ON r.oid = m.member JOIN pg_roles g ON g.oid = m.roleid WHERE g.rolname LIKE 'prj\_%' OR r.rolname LIKE '%\_app'
            UNION ALL SELECT 'database ' || coalesce(datacl::text, '') FROM pg_database WHERE datname = current_database()
            UNION ALL SELECT 'schema ' || nspname || ' ' || coalesce(nspacl::text, '') FROM pg_namespace WHERE nspname NOT LIKE 'pg\_%' AND nspname <> 'information_schema'
            UNION ALL SELECT 'table ' || n.nspname || '.' || c.relname || ' ' || coalesce(c.relacl::text, '') || ' ' || pg_get_userbyid(c.relowner)
              FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relkind = 'r' AND n.nspname NOT LIKE 'pg\_%' AND n.nspname <> 'information_schema'
            ORDER BY 1
            """, Cancel));

    private static async Task<string> SnapshotRolesAsync(string owner, Wire.Ids.ProjectId project) => string.Join(Environment.NewLine,
        await ColumnAsync(owner, """
            SELECT 'role ' || rolname || ' ' || concat_ws(',', rolcanlogin, rolinherit, rolsuper, rolcreaterole, rolcreatedb, rolbypassrls) FROM pg_roles WHERE rolname LIKE $1 || '%' OR rolname LIKE '%\_app'
            UNION ALL SELECT 'member ' || r.rolname || ' in ' || g.rolname || ' ' || m.inherit_option || ',' || m.set_option
              FROM pg_auth_members m JOIN pg_roles r ON r.oid = m.member JOIN pg_roles g ON g.oid = m.roleid WHERE g.rolname LIKE $1 || '%'
            UNION ALL SELECT 'schema ' || coalesce(nspacl::text, '') FROM pg_namespace WHERE nspname = $1
            UNION ALL SELECT 'grants ' || table_schema || '.' || table_name || ' ' || string_agg(privilege_type, ',' ORDER BY privilege_type)
              FROM information_schema.role_table_grants WHERE grantee LIKE '%\_app' GROUP BY table_schema, table_name
            ORDER BY 1
            """, Cancel, ProjectSchema.SchemaName(project, DatabaseId.DefaultOf(project))));
}
