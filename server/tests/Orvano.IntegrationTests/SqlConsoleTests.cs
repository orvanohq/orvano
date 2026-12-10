using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.SqlTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// <c>sql_query.run</c> (spec 0039): a query's columns, text values, counts, caps, dry run, the ignored key, errors and
/// the audit row (AC-6 to AC-9, AC-12, AC-15, AC-16, AC-18).
/// </summary>
public sealed class SqlConsoleTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_developer_reads_every_row_as_text_with_columns_and_an_audit_row() // covers: AC-2, AC-6, AC-7, AC-18
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "first", "second");
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel);

        var result = await client.RunSqlAsync(developer, project, "SELECT title, 1::bigint AS n, NULL::text AS nothing, now() IS NOT NULL, 12345678901234567890::numeric, title FROM notes ORDER BY title");

        Assert.Equal(
            ["title text", "n bigint", "nothing text", "?column? boolean", "numeric numeric", "title text"],
            result.GetProperty("columns").EnumerateArray().Select(c => $"{c.GetProperty("name").GetString()} {c.GetProperty("type").GetString()}"));
        Assert.Equal(
            [["first", "1", null, "t", "12345678901234567890", "first"], ["second", "1", null, "t", "12345678901234567890", "second"]],
            RowsOf(result));
        Assert.Equal(2, result.GetProperty("row_count").GetInt32());
        Assert.False(result.GetProperty("truncated").GetBoolean());
        Assert.False(result.GetProperty("values_truncated").GetBoolean());
        Assert.True(result.GetProperty("duration_ms").GetInt64() >= 0);

        var audit = Assert.Single(await SqlAuditsAsync(owner, project));
        Assert.Equal("ok", audit.GetProperty("outcome").GetString());
        Assert.Equal(2, audit.GetProperty("row_count").GetInt32());
        Assert.Equal(JsonValueKind.Null, audit.GetProperty("sqlstate").ValueKind);
        Assert.StartsWith("SELECT title, 1::bigint", audit.GetProperty("sql").GetString(), StringComparison.Ordinal);
        Assert.False(audit.GetProperty("sql_truncated").GetBoolean());
    }

    [Fact]
    public async Task The_query_runs_as_the_sql_login_in_a_read_only_read_committed_transaction_with_the_timeout() // covers: AC-1, AC-7
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);

        var result = await client.RunSqlAsync(admin, project, """
            SELECT current_setting('transaction_read_only'), current_setting('transaction_isolation'), current_setting('statement_timeout'),
                   current_user, session_user, current_setting('search_path'), current_setting('TimeZone'), current_setting('DateStyle'),
                   current_setting('application_name'), '2026-12-09 10:00:00+00'::timestamptz, '\x0102'::bytea
            """);

        var row = Assert.Single(RowsOf(result));
        var role = $"{project}_sql";
        Assert.Equal(["on", "read committed", "10s", role, role, project, "UTC", "ISO, MDY", "orvano-sql", "2026-12-09 10:00:00+00", "\\x0102"], row);
    }

    [Fact]
    public async Task Max_rows_caps_the_rows_and_says_so_only_when_more_exist() // covers: AC-6, AC-8
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);

        var over = await client.RunSqlAsync(admin, project, "SELECT g FROM generate_series(1, 1001) g", maxRows: 1000);
        Assert.Equal(1000, over.GetProperty("row_count").GetInt32());
        Assert.True(over.GetProperty("truncated").GetBoolean());
        Assert.Equal("1000", RowsOf(over)[^1][0]);

        var exact = await client.RunSqlAsync(admin, project, "SELECT g FROM generate_series(1, 1000) g", maxRows: 1000);
        Assert.Equal(1000, exact.GetProperty("row_count").GetInt32());
        Assert.False(exact.GetProperty("truncated").GetBoolean());

        var byDefault = await client.RunSqlAsync(admin, project, "SELECT g FROM generate_series(1, 501) g");
        Assert.Equal(500, byDefault.GetProperty("row_count").GetInt32());
        Assert.True(byDefault.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Long_values_are_cut_at_ten_thousand_code_points_without_splitting_a_pair() // covers: AC-8
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);

        var result = await client.RunSqlAsync(admin, project, "SELECT repeat('x', 20000), repeat('x', 9999) || '😀' || 'tail', repeat('y', 10000)");
        var row = Assert.Single(RowsOf(result));
        Assert.Equal(new string('x', 10_000), row[0]);
        Assert.Equal(new string('x', 9_999) + "😀", row[1]);
        Assert.Equal(new string('y', 10_000), row[2]);
        Assert.True(result.GetProperty("values_truncated").GetBoolean());

        var huge = await client.RunSqlAsync(admin, project, "SELECT repeat('z', 50000000)");
        Assert.Equal(new string('z', 10_000), Assert.Single(RowsOf(huge))[0]);
    }

    [Fact]
    public async Task Odd_types_come_back_as_their_text_form() // covers: AC-8
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);

        var result = await client.RunSqlAsync(admin, project,
            "SELECT 'a b'::tsvector, int4range(1, 3), ROW(1, 'x'), ARRAY[1, 2], '{\"a\": 1}'::jsonb, 1.5::float8, interval '1 day 2 hours', '2026-12-09'::date");
        Assert.Equal(["'a' 'b'", "[1,3)", "(1,x)", "{1,2}", "{\"a\": 1}", "1.5", "1 day 02:00:00", "2026-12-09"], Assert.Single(RowsOf(result)));
        Assert.Equal(["tsvector", "int4range", "record", "integer[]", "jsonb", "double precision", "interval", "date"],
            result.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("type").GetString()));
    }

    [Fact]
    public async Task A_dry_run_answers_the_columns_without_rows_or_an_audit_row() // covers: AC-15
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "one");

        var envelope = await JsonAsync(await client.SendAsync(Sql(admin, project, "SELECT title, pg_sleep(30) FROM notes", dryRun: true), Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(envelope.GetProperty("dry_run").GetBoolean());
        Assert.Empty(envelope.GetProperty("effects").GetProperty("sql").EnumerateArray());
        var result = envelope.GetProperty("result");
        Assert.Equal(["title", "pg_sleep"], result.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString()));
        Assert.Equal(0, result.GetProperty("rows").GetArrayLength());
        Assert.Equal(0, result.GetProperty("duration_ms").GetInt64());
        Assert.Empty(await SqlAuditsAsync(owner, project));

        await ApiTestHost.ProblemAsync(await client.SendAsync(Sql(admin, project, "SELECT nope FROM notes", dryRun: true), Cancel), HttpStatusCode.UnprocessableEntity, "db.sql_failed");
    }

    [Fact]
    public async Task Errors_carry_the_sqlstate_and_the_position_in_the_callers_text() // covers: AC-12, AC-18
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);

        var problem = await client.SqlProblemAsync(admin, project, "SELECT\n  title,\n  nope FROM notes", HttpStatusCode.UnprocessableEntity, "db.sql_failed");
        Assert.Equal("42703: column \"nope\" does not exist (at character 19)", problem.GetProperty("detail").GetString());
        var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
        Assert.Equal("42703", error.GetProperty("code").GetString());
        Assert.Equal("sql", error.GetProperty("field").GetString());

        var syntax = await client.SqlProblemAsync(admin, project, "SELECT FROM WHERE", HttpStatusCode.UnprocessableEntity, "db.sql_failed");
        Assert.StartsWith("42601: syntax error", syntax.GetProperty("detail").GetString(), StringComparison.Ordinal);

        var hinted = await client.SqlProblemAsync(admin, project, "SELECT nosuchfunction(1)", HttpStatusCode.UnprocessableEntity, "db.sql_failed");
        Assert.Contains("No function matches", hinted.GetProperty("hint").GetString(), StringComparison.Ordinal);

        var divide = await client.SqlProblemAsync(admin, project, "SELECT 1 / 0", HttpStatusCode.UnprocessableEntity, "db.sql_failed");
        Assert.Equal("22012: division by zero", divide.GetProperty("detail").GetString());

        var audits = await SqlAuditsAsync(owner, project);
        Assert.Equal(["failed", "failed", "failed", "failed"], audits.Select(a => a.GetProperty("outcome").GetString()));
        Assert.Equal(["42703", "42601", "42883", "22012"], audits.Select(a => a.GetProperty("sqlstate").GetString()));
    }

    [Theory]
    [InlineData("", "request.validation_failed")]
    [InlineData("   \n\t", "request.validation_failed")]
    [InlineData("-- only a comment", "db.sql_not_a_query")]
    [InlineData("DELETE FROM notes", "db.sql_not_a_query")]
    [InlineData("SELECT 1; SELECT 2", "db.sql_not_a_query")]
    [InlineData("SELECT ';'", "db.sql_not_a_query")]
    public async Task Text_checks_refuse_before_anything_runs(string sql, string code) // covers: AC-6, AC-9
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);

        var status = code == "request.validation_failed" ? HttpStatusCode.BadRequest : HttpStatusCode.UnprocessableEntity;
        await client.SqlProblemAsync(admin, project, sql, status, code);
    }

    [Fact]
    public async Task Trailing_semicolons_and_comments_are_dropped_and_comments_inside_strings_kept() // covers: AC-9
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);

        Assert.Equal([["1"]], RowsOf(await client.RunSqlAsync(admin, project, "/* lead */ (SELECT 1) ;;  -- done\n /* end */ ")));
        Assert.Equal([["a--b"]], RowsOf(await client.RunSqlAsync(admin, project, "select 'a--b'")));
        Assert.Equal([["x"]], RowsOf(await client.RunSqlAsync(admin, project, "WITH t AS (SELECT $$x$$ AS v) SELECT v FROM t")));
        Assert.Equal([["1"]], RowsOf(await client.RunSqlAsync(admin, project, "VALUES (1)")));
        Assert.Equal([], RowsOf(await client.RunSqlAsync(admin, project, "TABLE notes")));

        var problem = await client.SqlProblemAsync(admin, project, "  update notes set title = 'x'", HttpStatusCode.UnprocessableEntity, "db.sql_not_a_query");
        Assert.Equal("UPDATE is not a query.", problem.GetProperty("detail").GetString());
        var semicolon = await client.SqlProblemAsync(admin, project, "SELECT 1; DELETE FROM notes", HttpStatusCode.UnprocessableEntity, "db.sql_not_a_query");
        Assert.Equal("Only one statement can run here.", semicolon.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task An_idempotency_key_is_ignored_and_nothing_is_stored() // covers: AC-16
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin);

        for (var i = 0; i < 2; i++)
        {
            var request = Sql(admin, project, "SELECT clock_timestamp()");
            request.Headers.TryAddWithoutValidation("Idempotency-Key", "same-key-1");
            var response = await client.SendAsync(request, Cancel);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(response.Headers.Contains("Idempotency-Replayed"));
        }

        Assert.Equal(0L, await TenancyTestHelpers.ScalarAsync<long>(owner, "SELECT count(*) FROM core.idempotency_keys", Cancel));
        Assert.Equal(2, (await SqlAuditsAsync(owner, project)).Count);
    }
}
