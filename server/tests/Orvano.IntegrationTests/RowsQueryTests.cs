using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0032: filters, sort, keyset paging, count, limits and the query parameter rules (AC-1, AC-9 to AC-13, AC-22).</summary>
public sealed class RowsQueryTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object[] Books =
    [
        CreateTable("books"),
        AddColumn("books", "title", "text"),
        AddColumn("books", "pages", "integer"),
        AddColumn("books", "price", "decimal"),
        AddColumn("books", "out", "boolean"),
        AddColumn("books", "at", "datetime"),
        AddColumn("books", "genre", "enum", values: ["sf", "poetry", "history"]),
        AddColumn("books", "meta", "json"),
    ];

    private static async Task SeedAsync(HttpClient client, string key, string project)
    {
        var rows = new object[]
        {
            new { title = "Dune", pages = 412, price = "9.99", @out = false, at = "2026-01-01T00:00:00Z", genre = "sf" },
            new { title = "Odes", pages = 80, price = "4.50", @out = true, at = "2026-02-01T00:00:00Z", genre = "poetry" },
            new { title = "SPQR", pages = 608, price = "19.00", @out = false, at = "2026-03-01T00:00:00+01:00", genre = "history" },
            new { title = "100%_sure\\", pages = (int?)null, price = (string?)null, @out = (bool?)null, at = (string?)null, genre = (string?)null },
            new { title = "Hyperion", pages = 482, price = "9.99", @out = false, at = "2026-04-01T00:00:00Z", genre = "sf" },
        };
        await client.RowsJsonAsync(Rows(HttpMethod.Post, "books/bulk", key, project, new { rows }), HttpStatusCode.Created);
    }

    private static async Task<List<string?>> TitlesAsync(HttpClient client, string key, string project, string query) =>
        [.. (await client.ListAsync(key, project, "books?" + query)).Select(r => r.GetProperty("title").GetString())];

    private static string Q(string value) => Uri.EscapeDataString(value);

    [Fact]
    public async Task Filters_compare_by_column_type()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Books);
        await SeedAsync(client, key, project);

        Assert.Equal(["Dune", "Odes", "SPQR", "100%_sure\\", "Hyperion"], await TitlesAsync(client, key, project, ""));
        Assert.Equal(["Dune", "Hyperion"], await TitlesAsync(client, key, project, "filter=genre.eq.sf"));
        Assert.Equal(["Odes", "SPQR"], await TitlesAsync(client, key, project, "filter=genre.neq.sf"));
        Assert.Equal(["Dune", "SPQR", "Hyperion"], await TitlesAsync(client, key, project, "filter=pages.gte.412"));
        Assert.Equal(["Odes"], await TitlesAsync(client, key, project, "filter=pages.lt.100"));
        Assert.Equal(["SPQR"], await TitlesAsync(client, key, project, "filter=pages.gt.400,price.gte.10"));
        Assert.Equal(["Dune", "Hyperion"], await TitlesAsync(client, key, project, "filter=price.eq.9.990"));
        Assert.Equal(["Odes"], await TitlesAsync(client, key, project, "filter=out.eq.true"));
        Assert.Equal(["SPQR", "Hyperion"], await TitlesAsync(client, key, project, "filter=" + Q("at.gte.2026-02-28T23:00:00+00:00")));
        Assert.Equal(["Dune", "Odes"], await TitlesAsync(client, key, project, "filter=" + Q("title.in.(Dune,\"Odes\",Nope)")));
        Assert.Equal(["100%_sure\\"], await TitlesAsync(client, key, project, "filter=" + Q("title.contains.%_SURE\\")));
        Assert.Equal(["Hyperion"], await TitlesAsync(client, key, project, "filter=title.contains.PERI"));
        Assert.Equal(["100%_sure\\"], await TitlesAsync(client, key, project, "filter=pages.is_null.true"));
        Assert.Equal(4, (await TitlesAsync(client, key, project, "filter=pages.is_null.false")).Count);
        Assert.Equal(["Dune", "Hyperion"], await TitlesAsync(client, key, project, "filter=pages.gte.400,pages.lte.500"));
        Assert.Empty(await TitlesAsync(client, key, project, "filter=title.eq.null"));
        Assert.Empty(await TitlesAsync(client, key, project, "filter=" + Q("title.eq.\"\"")));

        Assert.Equal(2, (await client.RowsJsonAsync(Rows(HttpMethod.Get, "books/count?filter=genre.eq.sf", key, project))).GetProperty("count").GetInt64());
        Assert.Equal(5, (await client.RowsJsonAsync(Rows(HttpMethod.Get, "books/count", key, project))).GetProperty("count").GetInt64());
    }

    [Fact]
    public async Task A_bad_filter_names_the_condition_and_the_fix()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Books);

        async Task<JsonElement> Bad(string query, string code = "request.validation_failed") =>
            await client.RowsProblemAsync(Rows(HttpMethod.Get, "books?" + query, key, project), HttpStatusCode.BadRequest, code);

        var syntax = await Bad("filter=title.like.x");
        Assert.Equal(["query filter invalid_value"], Errors(syntax));
        Assert.Contains("position 7", syntax.GetProperty("detail").GetString(), StringComparison.Ordinal);
        var unknown = await Bad("filter=titel.eq.x", "db.column_not_found");
        Assert.Equal(["query filter[0] not_found"], Errors(unknown));
        Assert.Contains("'title'", unknown.GetProperty("hint").GetString(), StringComparison.Ordinal);
        Assert.Equal(["query filter[1] invalid_value"], Errors(await Bad("filter=title.eq.x,out.gt.true")));
        Assert.Equal(["query filter[0] invalid_value"], Errors(await Bad("filter=meta.eq.x")));
        Assert.Equal(["query filter[0] invalid_value"], Errors(await Bad("filter=genre.eq.novel")));
        Assert.Equal(["query filter[0] invalid_value"], Errors(await Bad("filter=pages.eq.1.5")));
        Assert.Equal(["query filter[0] invalid_value"], Errors(await Bad("filter=genre.contains.s")));
        var space = await Bad("filter=" + Q("at.eq.2026-01-01T00:00:00 01:00"));
        Assert.Contains("%2B", space.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(["query filter too_long"], Errors(await Bad("filter=" + string.Join(",", Enumerable.Repeat("pages.gt.1", 21)))));
        Assert.Equal(["query filter[0] too_long"], Errors(await Bad("filter=" + Q("pages.in.(" + string.Join(",", Enumerable.Range(0, 101)) + ")"))));
        Assert.Equal(["query filter too_long"], Errors(await Bad("filter=title.eq." + new string('x', 4100))));

        Assert.Equal(["query filter invalid_value"], Errors(await Bad("filter=title.eq.a&filter=title.eq.b")));
        Assert.Equal(["query filter invalid_value"], Errors(await Bad("filter=")));
        Assert.Equal(["query title unknown_field"], Errors(await Bad("title=eq.Dune")));
        Assert.Equal(["query sort unknown_field"], Errors(await client.RowsProblemAsync(Rows(HttpMethod.Get, "books/count?sort=title", key, project), HttpStatusCode.BadRequest, "request.validation_failed")));
    }

    [Fact]
    public async Task Sort_and_cursor_walk_every_row_once()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Books);
        await SeedAsync(client, key, project);

        Assert.Equal(["Odes", "Dune", "Hyperion", "SPQR", "100%_sure\\"], await TitlesAsync(client, key, project, "sort=pages"));
        Assert.Equal(["100%_sure\\", "SPQR", "Hyperion", "Dune", "Odes"], await TitlesAsync(client, key, project, "sort=-pages"));
        Assert.Equal(["100%_sure\\", "SPQR", "Dune", "Hyperion", "Odes"], await TitlesAsync(client, key, project, "sort=-price,title"));

        foreach (var sort in new[] { "pages", "-pages", "-price,title", "out,-at", "genre,-out,price" })
        {
            var seen = new List<string?>();
            string? cursor = null;
            do
            {
                var page = await client.RowsJsonAsync(Rows(HttpMethod.Get, $"books?sort={sort}&limit=2&select=title" + (cursor is null ? "" : "&cursor=" + Q(cursor)), key, project));
                seen.AddRange(page.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("title").GetString()));
                Assert.All(page.GetProperty("data").EnumerateArray(), r => Assert.Single(r.EnumerateObject()));
                cursor = page.GetProperty("next_cursor").GetString();
            }
            while (cursor is not null);

            Assert.Equal(await TitlesAsync(client, key, project, "sort=" + sort), seen);
        }

        var first = await client.RowsJsonAsync(Rows(HttpMethod.Get, "books?sort=pages&limit=2", key, project));
        var next = first.GetProperty("next_cursor").GetString()!;
        await client.RowsProblemAsync(Rows(HttpMethod.Get, "books?sort=-pages&limit=2&cursor=" + Q(next), key, project), HttpStatusCode.BadRequest, "pagination.cursor_invalid");
        await client.RowsProblemAsync(Rows(HttpMethod.Get, "books?sort=pages&limit=2&filter=out.eq.false&cursor=" + Q(next), key, project), HttpStatusCode.BadRequest, "pagination.cursor_invalid");
        await client.RowsProblemAsync(Rows(HttpMethod.Get, "books?sort=pages&limit=2&cursor=" + Q(next[..^4] + "AAAA"), key, project), HttpStatusCode.BadRequest, "pagination.cursor_invalid");

        async Task<List<string>> BadSort(string sort, string code = "request.validation_failed") =>
            Errors(await client.RowsProblemAsync(Rows(HttpMethod.Get, "books?sort=" + sort, key, project), HttpStatusCode.BadRequest, code));
        Assert.Equal(["query sort[1] invalid_value"], await BadSort("title,-title"));
        Assert.Equal(["query sort[0] invalid_value"], await BadSort("meta"));
        Assert.Equal(["query sort[3] too_long"], await BadSort("title,pages,price,at"));
        Assert.Equal(["query sort[0] not_found"], await BadSort("nope", "db.column_not_found"));
    }

    [Fact]
    public async Task A_sort_value_too_long_to_page_by_is_refused_and_a_new_column_is_usable_at_once()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin, Books);
        await client.InsertAsync(key, project, "books", new { title = new string('a', 9000) });
        await client.InsertAsync(key, project, "books", new { title = "b" });

        var problem = await client.RowsProblemAsync(Rows(HttpMethod.Get, "books?sort=title&limit=1", key, project), HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(["query sort too_long"], Errors(problem));

        await client.MigrateAsync(admin, project, AddColumn("books", "isbn", "text"));
        await client.InsertAsync(key, project, "books", new { title = "c", isbn = "978" });
        Assert.Equal(["c"], [.. (await client.ListAsync(key, project, "books?filter=isbn.eq.978")).Select(r => r.GetProperty("title").GetString())]);
    }
}
