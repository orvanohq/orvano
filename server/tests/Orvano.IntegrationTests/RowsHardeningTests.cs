using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0032 under pressure: the routing walk over every reserved name, hostile text in every place a request can put
/// it, and the rows meter (AC-1, AC-17, AC-19, AC-24).
/// </summary>
public sealed class RowsHardeningTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly string[] Reserved = ["tables", "migrations", "schema", "transactions", "types", "sql", "backups", "restores"];

    private static readonly HttpMethod[] Methods = [HttpMethod.Get, HttpMethod.Post, HttpMethod.Patch, HttpMethod.Delete];

    private static readonly string[] Suffixes = ["", "/count", "/bulk", "/01a25a00-0000-7000-8000-000000000000"];

    private static async Task<string> OutcomeAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Cancel);
        var code = text.Length > 0 && text[0] == '{' && JsonDocument.Parse(text).RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
        return $"{(int)response.StatusCode} {code}";
    }

    [Fact]
    public async Task Every_reserved_name_with_every_method_reaches_no_table_on_either_surface() // covers: AC-1, AC-19
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Table("posts", ("title", "text")));

        var seen = new List<string>();
        foreach (var name in Reserved)
        {
            foreach (var suffix in Suffixes)
            {
                foreach (var method in Methods)
                {
                    var body = method == HttpMethod.Post || method == HttpMethod.Patch ? new { title = "x" } : null;
                    var path = $"/v1/db/default/{name}{suffix}";
                    var asKey = await OutcomeAsync(await client.SendAsync(ContractCheck.Skip(WithKey(method, path, key, project, body)), Cancel));
                    var twin = $"/v1/db/default/tables/{name}/rows{suffix}";
                    var asMember = await OutcomeAsync(await client.SendAsync(ContractCheck.Skip(InProject(method, twin, admin, project, body)), Cancel));
                    seen.Add($"key {method} {path} -> {asKey}");
                    seen.Add($"member {method} {twin} -> {asMember}");
                }
            }
        }

        // A key reaches a management route only to be refused, and a reserved name never opens a table. A method no
        // route has answers 405. Nothing answers 2xx or 5xx.
        var allowed = new HashSet<string> { "404 db.table_not_found", "403 auth.forbidden", "405 route.method_not_allowed" };
        // POST /v1/db/default/transactions is transaction.run since spec 0038: a row body is not a transaction, and nothing runs.
        Assert.Contains("key POST /v1/db/default/transactions -> 400 request.unknown_field", seen);
        Assert.DoesNotContain(seen, s => s != "key POST /v1/db/default/transactions -> 400 request.unknown_field"
            && !allowed.Contains(s[(s.IndexOf("-> ", StringComparison.Ordinal) + 3)..]));
        Assert.Contains("key POST /v1/db/default/schema -> 404 db.table_not_found", seen);
        Assert.Contains("key GET /v1/db/default/schema -> 403 auth.forbidden", seen);
        // GET /v1/db/default/types is schema.types since spec 0036, a management route a key is refused; any other method still reaches no table.
        Assert.Contains("key GET /v1/db/default/types -> 403 auth.forbidden", seen);
        Assert.Contains("key POST /v1/db/default/types -> 404 db.table_not_found", seen);
        // POST /v1/db/default/sql is sql_query.run since spec 0039, a management route a key is refused; GET still reaches no table.
        Assert.Contains("key POST /v1/db/default/sql -> 403 auth.forbidden", seen);
        Assert.Contains("key GET /v1/db/default/sql -> 404 db.table_not_found", seen);
        Assert.Contains("member GET /v1/db/default/tables/migrations/rows -> 404 db.table_not_found", seen);
        Assert.Equal(0, (await client.RowsJsonAsync(Rows(HttpMethod.Get, "posts/count", key, project))).GetProperty("count").GetInt64());
    }

    [Fact]
    public async Task Tables_named_count_and_bulk_are_reachable_and_literal_segments_win() // covers: AC-1, AC-19
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, [.. Table("count", ("n", "integer")), .. Table("bulk", ("n", "integer"))]);

        var made = await client.InsertAsync(key, project, "count", new { n = 1 });
        await client.RowsJsonAsync(Rows(HttpMethod.Post, "count/bulk", key, project, new { rows = new[] { new { n = 2 }, new { n = 3 } } }), HttpStatusCode.Created);
        await client.RowsJsonAsync(Rows(HttpMethod.Post, "bulk/bulk", key, project, new { rows = new[] { new { n = 4 } } }), HttpStatusCode.Created);

        Assert.Equal(3, (await client.ListAsync(key, project, "count")).Count);
        Assert.Equal(3, (await client.RowsJsonAsync(Rows(HttpMethod.Get, "count/count", key, project))).GetProperty("count").GetInt64());
        Assert.Equal(1, (await client.RowsJsonAsync(Rows(HttpMethod.Get, "bulk/count", key, project))).GetProperty("count").GetInt64());
        Assert.Equal(1, (await client.RowsJsonAsync(Rows(HttpMethod.Get, $"count/{made.GetProperty("id").GetString()}", key, project))).GetProperty("n").GetInt32());

        // GET /v1/db/default/tables/count stays table.get, and the twin reaches the rows of count.
        var table = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/default/tables/count", admin, project), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal("count", table.GetProperty("name").GetString());
        Assert.Equal(3, (await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/default/tables/count/rows/count", admin, project), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("count").GetInt64());
    }

    [Fact]
    public async Task Hostile_text_stays_data_in_values_and_is_refused_as_a_name() // covers: AC-17
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Table("posts", ("title", "text"), ("n", "integer")));
        string[] hostile = ["'; DROP TABLE posts; --", "\" OR 1=1 --", "$1", "%' OR '%'='", "posts\"; SELECT pg_sleep(5); --", "ç¥žðŸ˜€‮", "\\x00"];

        foreach (var text in hostile)
        {
            var row = await client.InsertAsync(key, project, "posts", new { title = text, n = 1 });
            Assert.Equal(text, row.GetProperty("title").GetString());
        }

        foreach (var text in hostile)
        {
            var quoted = "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
            var found = await client.ListAsync(key, project, "posts?select=title&filter=" + Uri.EscapeDataString("title.eq." + quoted));
            Assert.Equal(text, Assert.Single(found).GetProperty("title").GetString());
            Assert.Single(await client.ListAsync(key, project, "posts?select=title&filter=" + Uri.EscapeDataString("title.contains." + quoted)));
        }

        // As a name, the same text is a syntax error on its own parameter, never SQL.
        foreach (var text in hostile)
        {
            var q = Uri.EscapeDataString(text);
            Assert.Equal("query filter invalid_value", Assert.Single(Errors(await client.RowsProblemAsync(Rows(HttpMethod.Get, $"posts?filter={q}.eq.1", key, project), HttpStatusCode.BadRequest, "request.validation_failed"))));
            Assert.Equal("query sort invalid_value", Assert.Single(Errors(await client.RowsProblemAsync(Rows(HttpMethod.Get, $"posts?sort={q}", key, project), HttpStatusCode.BadRequest, "request.validation_failed"))));
            Assert.Equal("query select invalid_value", Assert.Single(Errors(await client.RowsProblemAsync(Rows(HttpMethod.Get, $"posts?select={q}", key, project), HttpStatusCode.BadRequest, "request.validation_failed"))));
            await client.RowsProblemAsync(Rows(HttpMethod.Get, Uri.EscapeDataString(text), key, project), HttpStatusCode.NotFound, "db.table_not_found");
        }

        await client.RowsProblemAsync(RawRows(HttpMethod.Post, "posts", key, project, """{"title\"; DROP TABLE posts; --":"x"}"""), HttpStatusCode.BadRequest, "request.unknown_field");
        await client.RowsProblemAsync(Rows(HttpMethod.Post, "posts", key, project, new { n = "1; DROP TABLE posts" }), HttpStatusCode.BadRequest, "request.validation_failed");

        Assert.Equal(hostile.Length, (await client.RowsJsonAsync(Rows(HttpMethod.Get, "posts/count", key, project))).GetProperty("count").GetInt64());
    }

    [Fact]
    public async Task A_broken_unicode_escape_in_a_body_is_a_bad_request() // covers: AC-3
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Table("posts", ("title", "text"), ("meta", "json")));

        foreach (var body in (string[])["""{"title":"\ud800"}""", """{"meta":{"a":"\udc00"}}""", """{"\ud800":1}"""])
        {
            await client.RowsProblemAsync(RawRows(HttpMethod.Post, "posts", key, project, body), HttpStatusCode.BadRequest, "request.invalid");
            await client.RowsProblemAsync(RawRows(HttpMethod.Post, "posts/bulk", key, project, $$"""{"rows":[{{body}}]}"""), HttpStatusCode.BadRequest, "request.invalid");
            await client.RowsProblemAsync(RawRows(HttpMethod.Post, "transactions", key, project,
                $$"""{"steps":[{"op":"create","table":"posts","data":{{body}}}]}"""), HttpStatusCode.BadRequest, "request.invalid");
        }

        Assert.Equal(0, (await client.RowsJsonAsync(Rows(HttpMethod.Get, "posts/count", key, project))).GetProperty("count").GetInt64());
    }

    [Theory]
    [InlineData("1e200000")]
    [InlineData("1e-20000")]
    [InlineData("1e99999999999999999999")]
    public async Task A_number_postgres_cannot_hold_in_a_json_column_is_a_validation_failure(string number) // covers: AC-3
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Table("posts", ("title", "text"), ("meta", "json")));
        var id = (await client.RowsJsonAsync(RawRows(HttpMethod.Post, "posts", key, project, """{"title":"a"}"""), HttpStatusCode.Created)).GetProperty("id").GetString();
        var body = "{\"meta\":{\"a\":[" + number + "]}}";

        await client.RowsProblemAsync(RawRows(HttpMethod.Post, "posts", key, project, body), HttpStatusCode.BadRequest, "request.validation_failed");
        await client.RowsProblemAsync(RawRows(HttpMethod.Patch, $"posts/{id}", key, project, body), HttpStatusCode.BadRequest, "request.validation_failed");
        await client.RowsProblemAsync(RawRows(HttpMethod.Post, "posts/bulk", key, project, $$"""{"rows":[{{body}}]}"""), HttpStatusCode.BadRequest, "request.validation_failed");
        await client.RowsProblemAsync(RawRows(HttpMethod.Post, "transactions", key, project,
            $$"""{"steps":[{"op":"create","table":"posts","data":{{body}}}]}"""), HttpStatusCode.BadRequest, "request.validation_failed");
    }

    [Fact]
    public async Task The_first_and_last_times_are_stored_as_times_and_an_infinite_one_still_reads_filters_and_pages() // covers: AC-3, AC-9, AC-12
    {
        const string First = "0001-01-01T00:00:00.000000Z";
        const string Last = "9999-12-31T23:59:59.999999Z";
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Table("marks", ("n", "integer"), ("at", "datetime")));
        var table = $"\"{Infrastructure.Database.ProjectSchema.SchemaName(Wire.Ids.ProjectId.Parse(project, null), Wire.Ids.DatabaseId.DefaultOf(Wire.Ids.ProjectId.Parse(project, null)))}\".\"marks\"";

        Assert.Equal(First, (await client.InsertAsync(key, project, "marks", new { n = 1, at = First })).GetProperty("at").GetString());
        Assert.Equal(Last, (await client.InsertAsync(key, project, "marks", new { n = 2, at = Last })).GetProperty("at").GetString());
        Assert.Equal(["0001-01-01 00:00:00", "9999-12-31 23:59:59.999999"],
            await ColumnAsync(owner, $"SELECT (at AT TIME ZONE 'UTC')::text FROM {table} ORDER BY n", Cancel));

        // Rows an earlier version stored as -infinity: they read as the first time, match it in a filter, and no page
        // skips or repeats one.
        foreach (var n in (int[])[3, 4, 5])
        {
            await client.InsertAsync(key, project, "marks", new { n, at = "2026-01-01T00:00:00Z" });
        }

        await ColumnAsync(owner, $"UPDATE {table} SET at = CASE n WHEN 5 THEN 'infinity' ELSE '-infinity' END::timestamptz WHERE n >= 3 RETURNING n::text", Cancel);
        Assert.Equal([First, Last, First, First, Last], [.. (await client.ListAsync(key, project, "marks?sort=n")).Select(r => r.GetProperty("at").GetString())]);
        Assert.Equal([1, 3, 4], await FilterAsync($"at.eq.{First}"));
        Assert.Equal([2, 5], await FilterAsync($"at.neq.{First}"));
        Assert.Equal([1, 2, 3, 4, 5], await FilterAsync($"at.gte.{First}"));
        Assert.Equal([2, 5], await FilterAsync($"at.gt.{First}"));
        Assert.Equal([], await FilterAsync($"at.lt.{First}"));
        Assert.Equal([1, 3, 4], await FilterAsync($"at.lte.{First}"));
        Assert.Equal([1, 3, 4], await FilterAsync($"at.in.({First},2026-01-01T00:00:00Z)"));
        Assert.Equal([2, 5], await FilterAsync($"at.eq.{Last}"));
        Assert.Equal([1, 3, 4], await FilterAsync($"at.neq.{Last}"));
        Assert.Equal([1, 2, 3, 4, 5], await FilterAsync($"at.lte.{Last}"));
        Assert.Equal([], await FilterAsync($"at.gt.{Last}"));
        foreach (var sort in (string[])["at", "-at"])
        {
            var seen = new List<long>();
            string? cursor = null;
            do
            {
                var page = await client.RowsJsonAsync(Rows(HttpMethod.Get, $"marks?limit=1&sort={sort}{(cursor is null ? "" : "&cursor=" + cursor)}", key, project));
                seen.AddRange(page.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("n").GetInt64()));
                cursor = page.GetProperty("next_cursor").GetString();
            }
            while (cursor is not null && seen.Count < 10);

            Assert.Equal(sort == "at" ? [3, 4, 1, 2, 5] : [5, 2, 1, 3, 4], seen);
        }

        async Task<List<long>> FilterAsync(string filter) =>
            [.. (await client.ListAsync(key, project, "marks?sort=n&filter=" + Uri.EscapeDataString(filter))).Select(r => r.GetProperty("n").GetInt64())];
    }

    [Fact]
    public async Task A_json_default_is_taken_exactly_when_postgres_writes_its_numbers_in_a_thousand_digits() // covers: spec 0028, "Operations"
    {
        var (host, owner, _) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        string[] numbers =
        [
            "0", "-0.0", "12.50", "1e131071", "1e131072", "-1e131072", "9.9e131071", "12e131070", "12e131071", "0.1e131072", "0.001e131074", "0.001e131075",
            "1e-16383", "1e-16384", "1.5e-16382", "1.5E-16383", "1.000e-16381", "10000e-16387", "0e131072", "0e-16383", "0e-16384", "0.0e-16383", "0.00e+99",
            "0e1073741823", "0e1073741824", "1e2147483647", "1e2147483648", "0e99999999999999999999", "1e-99999999999999999999", "[1,{\"a\":1e200000}]",
            "1e999", "1e1000", "9.99e999", "9.99e1000", "0.001e1002", "0.001e1003", "1e-999", "1e-1000", "1.50e-997", "1.50e-998", "0e5000", "0e-999", "0e-1000", "-1.0e-998",
            "1.7976931348623157e308", "4.9406564584124654e-324", new string('7', 1000), new string('7', 1001), "0." + new string('7', 999), "0." + new string('7', 1000),
        ];

        foreach (var number in numbers)
        {
            using var parsed = JsonDocument.Parse(number);
            var ours = Modules.Database.Schema.DefaultValues.TryParse(Modules.Database.Schema.ColumnType.Json, parsed.RootElement, out _, out var code, out _);
            var theirs = true;
            try
            {
                theirs = Assert.Single(await ColumnAsync(owner, "SELECT ($1::text)::jsonb::text", Cancel, number)).Count(char.IsAsciiDigit) <= 1000;
            }
            catch (Npgsql.PostgresException exception) when (exception.SqlState == "22003")
            {
                theirs = false;
            }

            Assert.True(ours == theirs, $"{number}: the check says {ours}, Postgres {theirs}");
            Assert.True(ours || code == "invalid_value");
        }
    }

    [Fact]
    public async Task Each_rows_request_is_measured_by_operation_access_and_outcome() // covers: AC-24
    {
        var measured = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name.StartsWith("orvano.db.rows.", StringComparison.Ordinal))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => $" {t.Key}={t.Value}"))));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            measured.Add(instrument.Name + (value >= 0 ? string.Concat(tags.ToArray().OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => $" {t.Key}={t.Value}")) : " negative")));
        listener.Start();

        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["owner"], create: ["users"], update: ["owner"], delete: ["owner"]));
        var user = await client.SignedInUserAsync(key, project, Cancel);

        await client.InsertAsync(user.AccessToken, project, "notes", new { title = "a" });
        await client.ListAsync(key, project, "notes");
        await client.RowsProblemAsync(Rows(HttpMethod.Get, "nope", user.AccessToken, project), HttpStatusCode.NotFound, "db.table_not_found");
        await client.RowsProblemAsync(Rows(HttpMethod.Get, "notes?filter=nope.eq.1", key, project), HttpStatusCode.BadRequest, "db.column_not_found");

        Assert.Contains("orvano.db.rows.requests access=rules operation=create outcome=ok", measured);
        Assert.Contains("orvano.db.rows.duration access=rules operation=create outcome=ok", measured);
        Assert.Contains("orvano.db.rows.requests access=bypass operation=list outcome=ok", measured);
        Assert.Contains("orvano.db.rows.requests access=rules operation=list outcome=not_found", measured);
        Assert.Contains("orvano.db.rows.requests access=bypass operation=list outcome=invalid", measured);
        Assert.DoesNotContain("orvano.db.rows.duration negative", measured);
    }
}
