using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Database.Sql;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.SqlTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The SQL console's walls, attacked (spec 0039): the privilege wall with every other layer switched off, and every
/// write or escape a query can try through the endpoint, and through the runner with the text checks off (AC-3, AC-10).
/// </summary>
public sealed class SqlWallTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task With_read_only_switched_off_the_login_still_cannot_write_create_or_become_another_role() // covers: AC-3
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "keep");
        var (other, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["owner"]), "Other");
        var superuser = postgres.SuperuserFor(owner);
        await ExecuteAsync(superuser, $"CREATE SEQUENCE \"{project}\".counter", Cancel);
        await ExecuteAsync(superuser, $"ALTER SEQUENCE \"{project}\".counter OWNER TO \"{project}_owner\"", Cancel);
        var app = host.Services.GetRequiredService<DatabaseLogins>().AppUser;

        await using var opened = await OpenSqlLoginAsync(host, project);
        var connection = opened.Connection;
        await ExecAsync(connection, "SET default_transaction_read_only = off");
        Assert.Equal("off", (await new NpgsqlCommand("SHOW transaction_read_only", connection).ExecuteScalarAsync(Cancel))?.ToString());

        var states = new List<string>();
        foreach (var statement in new[]
                 {
                     "INSERT INTO notes (title) VALUES ('x')",
                     "UPDATE notes SET title = 'x'",
                     "DELETE FROM notes",
                     "TRUNCATE notes",
                     "MERGE INTO notes n USING (SELECT 1) s ON true WHEN MATCHED THEN DELETE",
                     "SELECT * FROM notes FOR UPDATE",
                     $"CREATE TABLE \"{project}\".extra (a int)",
                     "CREATE TABLE public.extra (a int)",
                     "CREATE TEMP TABLE extra (a int)",
                     "CREATE FUNCTION f() RETURNS int LANGUAGE sql AS 'SELECT 1'",
                     "SELECT nextval('counter')",
                     "SELECT setval('counter', 5)",
                     $"SET ROLE \"{project}_owner\"",
                     $"SET ROLE \"{project}_api\"",
                     $"SET ROLE \"{app}\"",
                     $"SELECT * FROM \"{other}\".notes",
                     "SELECT * FROM projects.projects",
                     "SELECT * FROM auth.users",
                     "SELECT * FROM core.audit_events",
                 })
        {
            states.Add($"{statement} -> {await SqlStateOfAsync(connection, statement)}");
        }

        Assert.All(states, line => Assert.EndsWith("-> 42501", line, StringComparison.Ordinal));
        Assert.Equal([["keep"]], RowsOf(await client.RunSqlAsync(admin, project, "SELECT title FROM notes")));
        Assert.Equal(0L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE c.relname = 'extra'", Cancel));
    }

    [Theory]
    [InlineData("WITH d AS (DELETE FROM notes RETURNING *) SELECT * FROM d", "db.sql_failed", "0A000")]
    [InlineData("SELECT * FROM notes FOR UPDATE", "db.sql_read_only", "25006")]
    [InlineData("SELECT * FROM notes FOR SHARE", "db.sql_read_only", "25006")]
    [InlineData("SELECT * FROM notes FOR NO KEY UPDATE", "db.sql_read_only", "25006")]
    [InlineData("SELECT * FROM notes FOR KEY SHARE", "db.sql_read_only", "25006")]
    // The first word is WITH, so the text checks pass it; the cursor only takes a query, so the write never parses.
    [InlineData("WITH x AS (SELECT 1) DELETE FROM notes", "db.sql_failed", "42601")]
    [InlineData("WITH x AS (SELECT 1) INSERT INTO notes (title) SELECT 'x'", "db.sql_failed", "42601")]
    [InlineData("WITH x AS (SELECT 1) UPDATE notes SET title = 'x'", "db.sql_failed", "42601")]
    // No password hash is readable, the SQL login's own included.
    [InlineData("SELECT rolpassword FROM pg_authid", "db.sql_failed", "42501")]
    [InlineData("SELECT passwd FROM pg_shadow", "db.sql_failed", "42501")]
    [InlineData("SELECT * INTO copied FROM notes", "db.sql_failed", "42601")]
    [InlineData("SELECT lo_create(0)", "db.sql_read_only", "25006")]
    [InlineData("SELECT lo_from_bytea(0, 'x')", "db.sql_read_only", "25006")]
    [InlineData("SELECT query_to_xml('DELETE FROM notes', true, true, '')", "db.sql_failed", "0A000")]
    [InlineData("SELECT pg_catalog.set_config('role', '{project}_owner', false), * FROM notes", "db.sql_failed", "42501")]
    [InlineData("SELECT set_config('session_authorization', '{project}_owner', false)", "db.sql_failed", "42501")]
    [InlineData("SELECT * FROM projects.projects", "db.sql_failed", "42501")]
    [InlineData("SELECT dblink_connect('x')", "db.sql_failed", "42883")]
    [InlineData("SELECT pg_read_file('/etc/passwd')", "db.sql_failed", "42501")]
    [InlineData("SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() LIMIT 1", "db.sql_failed", "42501")]
    [InlineData("SELECT pg_cancel_backend(pid) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() LIMIT 1", "db.sql_failed", "42501")]
    public async Task Every_write_or_escape_through_the_endpoint_is_refused_and_changes_nothing(string sql, string code, string sqlState) // covers: AC-10
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "keep");

        var problem = await client.SqlProblemAsync(admin, project, sql.Replace("{project}", project, StringComparison.Ordinal), HttpStatusCode.UnprocessableEntity, code);
        Assert.Equal(sqlState, Assert.Single(problem.GetProperty("errors").EnumerateArray()).GetProperty("code").GetString());

        Assert.Equal([["keep"]], RowsOf(await client.RunSqlAsync(admin, project, "SELECT title FROM notes")));
        Assert.Equal(0L, await ScalarAsync<long>(postgres.SuperuserFor(owner), "SELECT count(*) FROM pg_largeobject_metadata", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(postgres.SuperuserFor(owner), "SELECT count(*) FROM pg_class WHERE relname = 'copied'", Cancel));
    }

    [Fact]
    public async Task A_sequence_and_a_notification_and_a_session_setting_do_not_escape() // covers: AC-10
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "keep");
        var superuser = postgres.SuperuserFor(owner);
        await ExecuteAsync(superuser, $"CREATE SEQUENCE \"{project}\".counter", Cancel);
        await ExecuteAsync(superuser, $"ALTER SEQUENCE \"{project}\".counter OWNER TO \"{project}_owner\"", Cancel);

        var sequence = await client.SqlProblemAsync(admin, project, "SELECT nextval('counter')", HttpStatusCode.UnprocessableEntity, "db.sql_failed");
        Assert.Equal("42501", Assert.Single(sequence.GetProperty("errors").EnumerateArray()).GetProperty("code").GetString());

        // A notification is refused (spec 0101, AC-2), and none was ever delivered: the transaction never commits.
        await using var listener = new NpgsqlConnection(owner);
        await listener.OpenAsync(Cancel);
        await using (var listen = new NpgsqlCommand("LISTEN orvano_probe", listener))
        {
            await listen.ExecuteNonQueryAsync(Cancel);
        }

        var heard = false;
        listener.Notification += (_, _) => heard = true;
        await client.SqlProblemAsync(admin, project, "SELECT pg_notify('orvano_probe', 'x')", HttpStatusCode.UnprocessableEntity, "db.sql_failed");
        await listener.WaitAsync(TimeSpan.FromMilliseconds(500), Cancel);
        Assert.False(heard);

        // A session setting dies with the connection: the next run is read only again.
        await client.RunSqlAsync(admin, project, "SELECT set_config('default_transaction_read_only', 'off', false)");
        await client.SqlProblemAsync(admin, project, "SELECT lo_create(0)", HttpStatusCode.UnprocessableEntity, "db.sql_read_only");
        Assert.Equal(0L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM pg_largeobject_metadata", Cancel));
    }

    [Theory]
    [InlineData("SELECT 1; DELETE FROM notes")]
    [InlineData("SELECT 1; COMMIT; DELETE FROM notes")]
    [InlineData("SELECT * FROM (SELECT 1) x; DELETE FROM notes; --")]
    [InlineData("SELECT 1; SET default_transaction_read_only = off; DELETE FROM notes")]
    [InlineData("SELECT 1; END; BEGIN READ WRITE; DELETE FROM notes; COMMIT")]
    public async Task With_the_text_checks_off_a_second_statement_still_changes_nothing(string sql) // covers: AC-10
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "keep");

        using (var scope = host.Services.CreateScope())
        {
            var run = await scope.ServiceProvider.GetRequiredService<SqlRunner>()
                .RunAsync(ProjectId.Parse(project, null), DatabaseId.DefaultOf(ProjectId.Parse(project, null)), sql, 500, dryRun: false, Cancel, checkText: false);
            Assert.NotEqual(SqlOutcome.Ok, run.Outcome);
        }

        Assert.Equal([["keep"]], RowsOf(await client.RunSqlAsync(admin, project, "SELECT title FROM notes")));
    }

    [Theory]
    [InlineData("SELECT 1; CREATE TABLE evil (a int)")]
    [InlineData("SELECT 1; CREATE TEMP TABLE evil (a int)")]
    [InlineData("SELECT 1; DROP TABLE notes")]
    [InlineData("SELECT 1; ALTER TABLE notes ADD COLUMN evil int")]
    [InlineData("SELECT 1; GRANT ALL ON notes TO PUBLIC")]
    [InlineData("SELECT 1; CREATE FUNCTION evil() RETURNS int LANGUAGE sql AS 'SELECT 1'")]
    [InlineData("SELECT 1; COMMIT; CREATE TABLE evil (a int)")]
    [InlineData("SELECT 1; SET default_transaction_read_only = off; DROP TABLE notes")]
    public async Task With_the_text_checks_off_ddl_changes_no_part_of_the_schema(string sql) // covers: AC-3, AC-10
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "keep");
        var superuser = postgres.SuperuserFor(owner);
        const string Shape = """
            SELECT (SELECT count(*) FROM pg_attribute WHERE attrelid = format('%I.notes', $1::text)::regclass AND attnum > 0 AND NOT attisdropped)
                || ':' || (SELECT count(*) FROM pg_class WHERE relname = 'evil')
                || ':' || (SELECT count(*) FROM pg_proc WHERE proname = 'evil')
                || ':' || coalesce((SELECT relacl::text FROM pg_class WHERE oid = format('%I.notes', $1::text)::regclass), '')
            """;
        var before = await ScalarAsync<string>(superuser, Shape, Cancel, project);

        using (var scope = host.Services.CreateScope())
        {
            var run = await scope.ServiceProvider.GetRequiredService<SqlRunner>()
                .RunAsync(ProjectId.Parse(project, null), DatabaseId.DefaultOf(ProjectId.Parse(project, null)), sql, 500, dryRun: false, Cancel, checkText: false);
            Assert.NotEqual(SqlOutcome.Ok, run.Outcome);
        }

        Assert.Equal(before, await ScalarAsync<string>(superuser, Shape, Cancel, project));
        Assert.Equal([["keep"]], RowsOf(await client.RunSqlAsync(admin, project, "SELECT title FROM notes")));
    }
}
