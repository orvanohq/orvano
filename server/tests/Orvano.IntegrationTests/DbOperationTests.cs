using System.Net;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The column types, defaults, indexes, relations and every operation of spec 0028 (AC-4 to AC-8, AC-16), on real Postgres.</summary>
public sealed class DbOperationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Nasty = "it's \"q\" \\ $$ ; -- é 日本";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_type_stores_its_values_and_defaults_exactly()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var json = new Dictionary<string, object?> { ["a"] = "it's $$;", ["b"] = new object?[] { 1, 2.5, null } };
        await client.CreateBucketAsync(admin, project, new { name = "files" });

        await client.MigrateAsync(admin, project,
            CreateTable("authors"),
            CreateTable("things"),
            AddColumn("things", "t", "text", @default: Nasty),
            AddColumn("things", "n", "integer", @default: -12),
            AddColumn("things", "d", "decimal", @default: "12.50"),
            AddColumn("things", "b", "boolean", @default: true),
            AddColumn("things", "at", "datetime", @default: "2026-01-02T03:04:05+02:00"),
            AddColumn("things", "now_at", "datetime", @default: "now"),
            AddColumn("things", "j", "json", @default: json),
            AddColumn("things", "e", "enum", @default: "draft", values: ["draft", "published"]),
            AddColumn("things", "f", "file", bucket: "files"),
            AddColumn("things", "r", "relation", references: "authors"),
            AddColumn("things", "title", "text", required: true, @default: "untitled"));

        Assert.Equal(["id uuid true", "created_at timestamp with time zone true", "updated_at timestamp with time zone true", "owner_id uuid false",
                "t text false", "n bigint false", "d numeric false", "b boolean false", "at timestamp with time zone false", "now_at timestamp with time zone false",
                "j jsonb false", "e text false", "f uuid false", "r uuid false", "title text true"],
            await ColumnAsync(owner, ColumnsSql, Cancel, project, "things"));

        await AsRoleAsync(host, project, "owner", "INSERT INTO things DEFAULT VALUES");
        Assert.Equal([Nasty], await AsRoleAsync(host, project, "owner", "SELECT t FROM things"));
        Assert.Equal(["-12|12.50|true|true|true|draft|untitled"], await AsRoleAsync(host, project, "owner",
            "SELECT n || '|' || d || '|' || b || '|' || (at = '2026-01-02T01:04:05Z') || '|' || (now_at = created_at) || '|' || e || '|' || title FROM things"));
        Assert.Equal(["true"], await AsRoleAsync(host, project, "owner", """SELECT (j = '{"a": "it''s $$;", "b": [1, 2.5, null]}'::jsonb)::text FROM things"""));

        var author = (await AsRoleAsync(host, project, "owner", "INSERT INTO authors DEFAULT VALUES RETURNING id")).Single()!;
        var file = Guid.NewGuid();
        await AsRoleAsync(host, project, "owner", "INSERT INTO things (t, n, d, b, j, e, f, r) VALUES ($1, $2, $3, $4, $5::jsonb, $6, $7, $8::uuid)",
            "plain", 9_007_199_254_740_993L, 0.000001m, false, "[true]", "published", file, author);
        Assert.Equal([$"9007199254740993|0.000001|false|[true]|published|{file}|{author}"], await AsRoleAsync(host, project, "owner",
            "SELECT n || '|' || d || '|' || b || '|' || j || '|' || e || '|' || f || '|' || r FROM things WHERE t = 'plain'"));

        await AssertPostgresErrorAsync("23514", () => AsRoleAsync(host, project, "owner", "INSERT INTO things (e) VALUES ('archived')"));
        await AssertPostgresErrorAsync("23502", () => AsRoleAsync(host, project, "owner", "INSERT INTO things (title) VALUES (NULL)"));
        await AssertPostgresErrorAsync("23503", () => AsRoleAsync(host, project, "owner", "INSERT INTO things (r) VALUES ($1)", Guid.NewGuid()));

        var things = (await client.SchemaAsync(admin, project)).GetProperty("tables").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "things");
        var columns = things.GetProperty("columns").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!);
        Assert.Equal("2026-01-02T01:04:05.000000Z", columns["at"].GetProperty("default").GetString());
        Assert.Equal(-12, columns["n"].GetProperty("default").GetInt64());
        Assert.Equal("restrict", columns["r"].GetProperty("on_delete").GetString());
        Assert.Equal("authors", columns["r"].GetProperty("references").GetString());
        Assert.True(columns["id"].GetProperty("system").GetBoolean());
        Assert.Equal("uuid", columns["id"].GetProperty("type").GetString());
    }

    [Fact]
    public async Task A_bad_default_is_refused_at_plan_and_nothing_is_stored()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        var problem = await ProblemAsync(await client.PlanAsync(admin, project,
        [
            CreateTable("posts"),
            AddColumn("posts", "j", "json", @default: new { bad = "a\0b" }),
            AddColumn("posts", "n", "integer", @default: 1.5),
            AddColumn("posts", "d", "decimal", @default: "1e5"),
            AddColumn("posts", "at", "datetime", @default: "2026-01-02 03:04"),
            AddColumn("posts", "f", "file", @default: "x", bucket: "files"),
        ]), HttpStatusCode.BadRequest, "request.validation_failed");

        Assert.Equal(["operations[1].default", "operations[2].default", "operations[3].default", "operations[4].default", "operations[5].default"],
            problem.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("field").GetString()));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM db_meta.migrations", Cancel));
    }

    [Fact]
    public async Task Indexes_are_named_by_rule_enforce_uniqueness_and_refuse_a_name_conflict()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var longTable = new string('a', 40);
        var longColumn = new string('b', 30);

        await client.MigrateAsync(admin, project,
            CreateTable("authors"),
            AddColumn("authors", "email", "text", unique: true),
            AddColumn("authors", "name", "text"),
            Op("create_index", "authors", new { columns = L("name", "created_at") }),
            CreateTable(longTable),
            AddColumn(longTable, longColumn, "text"),
            Op("create_index", longTable, new { columns = L(longColumn), unique = true }),
            CreateTable("a_b"),
            AddColumn("a_b", "c", "text"),
            Op("create_index", "a_b", new { columns = L("c") }));

        var tables = (await client.SchemaAsync(admin, project)).GetProperty("tables").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);
        Assert.Equal(["authors_email_key", "authors_name_created_at_idx", "authors_owner_id_idx"],
            tables["authors"].GetProperty("indexes").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        var hashed = tables[longTable].GetProperty("indexes").EnumerateArray().Select(i => i.GetProperty("name").GetString()!).Single(n => n.EndsWith("_key", StringComparison.Ordinal));
        Assert.Equal(63, hashed.Length);
        Assert.Matches("^a{40}_b{9}_[0-9a-f]{8}_key$", hashed);

        await AsRoleAsync(host, project, "owner", "INSERT INTO authors (email) VALUES ('ada@example.com')");
        await AssertPostgresErrorAsync("23505", () => AsRoleAsync(host, project, "owner", "INSERT INTO authors (email) VALUES ('ada@example.com')"));

        var conflict = await ProblemAsync(await client.PlanAsync(admin, project,
            [CreateTable("a"), AddColumn("a", "b_c", "text"), Op("create_index", "a", new { columns = L("b_c") })]),
            HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        var error = Assert.Single(conflict.GetProperty("errors").EnumerateArray());
        Assert.Equal(("operations[2].columns", "name_conflict"), (error.GetProperty("field").GetString(), error.GetProperty("code").GetString()));

        var exists = await ProblemAsync(await client.PlanAsync(admin, project, [Op("create_index", "authors", new { columns = L("email"), unique = true })]),
            HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        Assert.Equal("index_exists", exists.GetProperty("errors")[0].GetProperty("code").GetString());
        var system = await ProblemAsync(await client.PlanAsync(admin, project, [Op("drop_index", "authors", new { index = "authors_owner_id_idx" })]),
            HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        Assert.Equal("system_index", system.GetProperty("errors")[0].GetProperty("code").GetString());
        var json = await ProblemAsync(await client.PlanAsync(admin, project, [AddColumn("authors", "meta", "json"), Op("create_index", "authors", new { columns = L("meta") })]),
            HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        Assert.Equal(("operations[1].columns[0]", "not_indexable"), (json.GetProperty("errors")[0].GetProperty("field").GetString(), json.GetProperty("errors")[0].GetProperty("code").GetString()));

        await client.MigrateAsync(admin, project, Op("drop_index", "authors", new { index = "authors_name_created_at_idx" }));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_indexes WHERE schemaname = $1 AND indexname = 'authors_name_created_at_idx'", Cancel, project));
    }

    [Fact]
    public async Task Relations_restrict_cascade_or_clear_and_a_referenced_table_drops_only_after_its_references()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        await client.MigrateAsync(admin, project,
            CreateTable("authors"),
            CreateTable("posts"),
            AddColumn("posts", "author_id", "relation", references: "authors", onDelete: "set_null"),
            AddColumn("posts", "parent_id", "relation", references: "posts", onDelete: "cascade"),
            CreateTable("tags"),
            AddColumn("tags", "author_id", "relation", references: "authors", required: true),
            AddColumn("tags", "post_id", "relation", references: "posts", onDelete: "cascade", unique: true));

        var author = (await AsRoleAsync(host, project, "owner", "INSERT INTO authors DEFAULT VALUES RETURNING id")).Single()!;
        var other = (await AsRoleAsync(host, project, "owner", "INSERT INTO authors DEFAULT VALUES RETURNING id")).Single()!;
        var post = (await AsRoleAsync(host, project, "owner", "INSERT INTO posts (author_id) VALUES ($1::uuid) RETURNING id", author)).Single()!;
        await AsRoleAsync(host, project, "owner", "INSERT INTO posts (parent_id) VALUES ($1::uuid)", post);
        await AsRoleAsync(host, project, "owner", "INSERT INTO tags (author_id, post_id) VALUES ($1::uuid, $2::uuid)", other, post);

        await AssertPostgresErrorAsync("23503", () => AsRoleAsync(host, project, "owner", "DELETE FROM authors WHERE id = $1::uuid", other));
        await AsRoleAsync(host, project, "owner", "DELETE FROM authors WHERE id = $1::uuid", author);
        Assert.Equal([null], await AsRoleAsync(host, project, "owner", "SELECT author_id FROM posts WHERE id = $1::uuid", post));
        await AsRoleAsync(host, project, "owner", "DELETE FROM posts WHERE id = $1::uuid", post);
        Assert.Equal(["0|0"], await AsRoleAsync(host, project, "owner", "SELECT (SELECT count(*) FROM posts) || '|' || (SELECT count(*) FROM tags)"));

        var referenced = await ProblemAsync(await client.PlanAsync(admin, project, [Op("drop_table", "authors")]), HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        Assert.Equal("referenced", referenced.GetProperty("errors")[0].GetProperty("code").GetString());
        var setNull = await ProblemAsync(await client.PlanAsync(admin, project, [AddColumn("posts", "x_id", "relation", references: "authors", required: true, onDelete: "set_null")]),
            HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        Assert.Equal("required_set_null", setNull.GetProperty("errors")[0].GetProperty("code").GetString());
        var missing = await ProblemAsync(await client.PlanAsync(admin, project, [AddColumn("posts", "x_id", "relation", references: "nowhere")]),
            HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        Assert.Equal("relation_target_not_found", missing.GetProperty("errors")[0].GetProperty("code").GetString());

        var plan = await client.PlannedAsync(admin, project, Op("drop_column", "posts", new { column = "author_id" }), Op("drop_column", "tags", new { column = "author_id" }), Op("drop_table", "authors"));
        Assert.Equal(["authors", "posts.author_id", "tags.author_id"], plan.GetProperty("confirm").EnumerateArray().Select(c => c.GetString()));
        await JsonAsync(await client.ApplyAsync(admin, project, plan.GetProperty("id").GetString()!, ["tags.author_id", "authors", "posts.author_id"]), HttpStatusCode.OK, Cancel);
        Assert.Equal(["posts", "tags"], (await client.SchemaAsync(admin, project)).GetProperty("tables").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Renames_move_names_and_references_and_free_the_old_names()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.MigrateAsync(admin, project,
            CreateTable("posts"),
            AddColumn("posts", "status", "enum", values: ["draft", "live"]),
            AddColumn("posts", "slug", "text", unique: true),
            Op("create_index", "posts", new { columns = L("status", "created_at") }),
            CreateTable("comments"),
            AddColumn("comments", "post_id", "relation", references: "posts"));

        var renamed = await client.MigrateAsync(admin, project,
            Op("rename_table", "posts", new { new_name = "articles" }),
            Op("rename_column", "articles", new { column = "status", new_name = "state" }),
            CreateTable("posts"));

        Assert.Equal(["articles", "posts"], renamed.GetProperty("tables").EnumerateArray().Select(t => t.GetString()));
        var tables = (await client.SchemaAsync(admin, project)).GetProperty("tables").EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!);
        Assert.Equal(["articles_owner_id_idx", "articles_slug_key", "articles_state_created_at_idx"],
            tables["articles"].GetProperty("indexes").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        Assert.Equal("articles", tables["comments"].GetProperty("columns").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "post_id").GetProperty("references").GetString());
        var catalog = await ColumnAsync(postgres.SuperuserFor(owner), """
            SELECT c.relname FROM pg_class c WHERE c.relnamespace = $1::regnamespace AND c.relkind IN ('r', 'i') ORDER BY c.relname COLLATE "C"
            """, Cancel, project);
        Assert.Equal(["articles", "articles_owner_id_idx", "articles_pkey", "articles_slug_key", "articles_state_created_at_idx", "comments", "comments_owner_id_idx",
            "comments_pkey", "comments_post_id_idx", "posts", "posts_owner_id_idx", "posts_pkey"], catalog);
        Assert.Equal(["articles_state_enum"], await ColumnAsync(postgres.SuperuserFor(owner),
            "SELECT conname FROM pg_constraint WHERE conrelid = format('%I.articles', $1::text)::regclass AND contype = 'c'", Cancel, project));
        Assert.Contains(renamed.GetProperty("warnings").EnumerateArray(), w => w.GetProperty("kind").GetString() == "breaking");
    }

    [Fact]
    public async Task Alter_and_drop_column_change_the_table_in_the_documented_order()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.MigrateAsync(admin, project,
            CreateTable("authors"),
            CreateTable("posts"),
            AddColumn("posts", "status", "enum", values: ["draft", "live", "old"], @default: "old"),
            AddColumn("posts", "author_id", "relation", references: "authors"),
            AddColumn("posts", "title", "text"),
            Op("create_index", "posts", new { columns = L("title", "status") }));

        var plan = await client.PlannedAsync(admin, project,
            Op("alter_column", "posts", new { column = "status", values = L("draft", "live"), @default = "draft" }),
            Op("alter_column", "posts", new { column = "author_id", on_delete = "cascade" }),
            Op("alter_column", "posts", new { column = "title", required = true, @default = "untitled" }),
            Op("drop_column", "posts", new { column = "title" }));
        var sql = plan.GetProperty("sql").EnumerateArray().Select(s => s.GetString()!).ToList();
        Assert.Contains("DROP CONSTRAINT \"posts_status_enum\"", sql[0], StringComparison.Ordinal);
        Assert.Contains("SET DEFAULT 'draft'::text", sql[1], StringComparison.Ordinal);
        Assert.Contains("ADD CONSTRAINT \"posts_status_enum\" CHECK (\"status\" IN ('draft', 'live'))", sql[2], StringComparison.Ordinal);
        Assert.Equal(["posts.title"], plan.GetProperty("confirm").EnumerateArray().Select(c => c.GetString()));
        var kinds = plan.GetProperty("warnings").EnumerateArray().Select(w => (w.GetProperty("operation").GetInt32(), w.GetProperty("kind").GetString())).ToList();
        Assert.Equal([(0, "locks"), (0, "breaking"), (0, "may_fail"), (1, "may_fail"), (2, "may_fail"), (3, "destructive")], kinds);
        Assert.Contains("posts_title_status_idx", plan.GetProperty("warnings").EnumerateArray().Last().GetProperty("message").GetString(), StringComparison.Ordinal);

        await JsonAsync(await client.ApplyAsync(admin, project, plan.GetProperty("id").GetString()!, ["posts.title"]), HttpStatusCode.OK, Cancel);
        var posts = (await client.SchemaAsync(admin, project)).GetProperty("tables").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "posts");
        Assert.DoesNotContain(posts.GetProperty("columns").EnumerateArray(), c => c.GetProperty("name").GetString() == "title");
        Assert.Equal(["posts_author_id_idx", "posts_owner_id_idx"], posts.GetProperty("indexes").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(["c"], await ColumnAsync(postgres.SuperuserFor(owner),
            "SELECT confdeltype::text FROM pg_constraint WHERE conname = 'posts_author_id_fkey' AND connamespace = $1::regnamespace", Cancel, project));

        var noChange = await ProblemAsync(await client.PlanAsync(admin, project, [Op("alter_column", "posts", new { column = "status", @default = "draft" })]),
            HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        Assert.Equal("no_change", noChange.GetProperty("errors")[0].GetProperty("code").GetString());
        var notInValues = await ProblemAsync(await client.PlanAsync(admin, project, [Op("alter_column", "posts", new { column = "status", values = L("live") })]),
            HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        Assert.Equal(("operations[0].values", "default_not_in_values"),
            (notInValues.GetProperty("errors")[0].GetProperty("field").GetString(), notInValues.GetProperty("errors")[0].GetProperty("code").GetString()));
        var system = await ProblemAsync(await client.PlanAsync(admin, project, [Op("drop_column", "posts", new { column = "created_at" })]),
            HttpStatusCode.UnprocessableEntity, "db.migration_invalid");
        Assert.Equal("system_column", system.GetProperty("errors")[0].GetProperty("code").GetString());
    }
}
