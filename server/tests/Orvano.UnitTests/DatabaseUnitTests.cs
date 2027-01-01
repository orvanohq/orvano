using System.Text.Json;
using Orvano.Modules.Database.Changes;
using Orvano.Modules.Database.Databases;
using Orvano.Modules.Database.Schema;

namespace Orvano.UnitTests;

/// <summary>
/// The pure parts of spec 0028: SQL text, generated names, default values, the shape rules and the planner
/// (AC-5, AC-6, AC-8 to AC-10, AC-16, AC-19).
/// </summary>
public sealed class DatabaseUnitTests
{
    private static readonly PlanTarget Target = new("prj_01h455vb4pex5vsknk084sn02q", "prj_01h455vb4pex5vsknk084sn02q_api");

    // ---- SQL text -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("posts")]
    [InlineData("a")]
    [InlineData("a_1")]
    public void A_good_name_is_quoted(string name) => Assert.Equal("\"" + name + "\"", SqlText.Quote(name));

    [Theory]
    [InlineData("Posts")]
    [InlineData("1posts")]
    [InlineData("po\"sts")]
    [InlineData("po sts")]
    [InlineData("")]
    public void A_bad_name_never_reaches_sql(string name) => Assert.Throws<InvalidOperationException>(() => SqlText.Quote(name));

    [Fact]
    public void Text_literals_double_quotes_keep_everything_else_and_refuse_nul()
    {
        Assert.Equal("'it''s \\ $$; Zoë'", SqlText.TextLiteral("it's \\ $$; Zoë"));
        Assert.Equal("'{\"a\": \"b''c\"}'::jsonb", SqlText.JsonLiteral("{\"a\": \"b'c\"}"));
        Assert.Throws<InvalidOperationException>(() => SqlText.TextLiteral("a\0b"));
    }

    [Fact]
    public void Generated_names_fit_63_characters_with_a_stable_hash()
    {
        Assert.Equal("posts_title_idx", SqlText.IndexName("posts", ["title"], unique: false));
        Assert.Equal("posts_status_created_at_key", SqlText.IndexName("posts", ["status", "created_at"], unique: true));
        Assert.Equal("posts_author_id_fkey", SqlText.ForeignKeyName("posts", "author_id"));
        Assert.Equal("posts_pkey", SqlText.PrimaryKeyName("posts"));

        var table = new string('a', 40);
        var column = new string('b', 30);
        var name = SqlText.IndexName(table, [column], unique: false);
        Assert.Equal(63, name.Length);
        Assert.Matches("^a{40}_b{9}_[0-9a-f]{8}_idx$", name);
        Assert.Equal(name, SqlText.IndexName(table, [column], unique: false));
        Assert.NotEqual(name, SqlText.IndexName(table, [column + "c"], unique: false));
    }

    // ---- Default values -------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("integer", "42", "42")]
    [InlineData("integer", "-9223372036854775808", "-9223372036854775808")]
    [InlineData("decimal", "\"12.50\"", "'12.50'::numeric")]
    [InlineData("boolean", "true", "true")]
    [InlineData("text", "\"it's\"", "'it''s'::text")]
    [InlineData("datetime", "\"now\"", "now()")]
    [InlineData("datetime", "\"2026-12-08T10:00:00+02:00\"", "'2026-12-08T08:00:00.000000Z'::timestamptz")]
    [InlineData("json", "{\"a\":[1,2]}", "'{\"a\":[1,2]}'::jsonb")]
    public void A_good_default_parses_and_renders_by_type(string typeName, string json, string literal)
    {
        var type = TypeOf(typeName);
        Assert.True(DefaultValues.TryParse(type, Parse(json), out var canonical, out _, out _));
        Assert.Equal(literal, DefaultValues.Literal(type, canonical));
    }

    [Theory]
    [InlineData("integer", "1.5")]
    [InlineData("integer", "9223372036854775808")]
    [InlineData("integer", "\"1\"")]
    [InlineData("decimal", "\"1e5\"")]
    [InlineData("decimal", "\"1.\"")]
    [InlineData("boolean", "\"true\"")]
    [InlineData("text", "\"bell\\u0007\"")]
    [InlineData("datetime", "\"2026-12-08T10:00:00\"")]
    [InlineData("datetime", "\"tomorrow\"")]
    [InlineData("json", "null")]
    [InlineData("json", "\"a\\u0000b\"")]
    public void A_bad_default_is_refused(string typeName, string json) =>
        Assert.False(DefaultValues.TryParse(TypeOf(typeName), Parse(json), out _, out _, out _));

    [Theory]
    [InlineData("text", "\"\\ud800\"")]
    [InlineData("enum", "\"\\udc00x\"")]
    [InlineData("decimal", "\"\\ud800\"")]
    [InlineData("datetime", "\"\\ud800\"")]
    [InlineData("json", "{\"a\":[\"\\ud800\"]}")]
    [InlineData("json", "{\"\\ud800\":1}")]
    public void A_default_with_a_broken_unicode_escape_is_refused(string typeName, string json)
    {
        Assert.False(DefaultValues.TryParse(TypeOf(typeName), Parse(json), out _, out var code, out _));
        Assert.Equal("invalid_value", code);
    }

    [Fact]
    public void A_text_default_past_1000_characters_is_refused() =>
        Assert.False(DefaultValues.TryParse(ColumnType.Text, Parse(JsonSerializer.Serialize(new string('x', 1001))), out _, out _, out _));

    // ---- Shape rules ----------------------------------------------------------------------------------------------

    [Fact]
    public void The_shape_check_lists_every_failure()
    {
        var errors = OperationValidator.Validate(new string('d', 201),
        [
            new MigrationOperation { Type = "create_table", Table = "Posts" },
            new MigrationOperation { Type = "create_table", Table = "orvano_things" },
            new MigrationOperation { Type = "add_column", Table = "posts", Column = "id", ColumnType = "text" },
            new MigrationOperation { Type = "drop_table", Table = "posts", Column = "title" },
            new MigrationOperation { Type = "create_index", Table = "posts", Columns = ["a", "b", "c", "d", "e", "f", "g", "h", "i"] },
        ]);

        Assert.Equal([
            ("description", "too_long"), ("operations[0].table", "invalid_format"), ("operations[1].table", "reserved_name"),
            ("operations[2].column", "reserved_name"), ("operations[3].column", "invalid"), ("operations[4].columns", "too_long"),
        ], errors.Select(e => (e.Field, e.Code)));
    }

    [Fact]
    public void More_than_500_operations_is_refused()
    {
        var operations = Enumerable.Range(0, 501).Select(i => new MigrationOperation { Type = "create_table", Table = $"t{i}" }).ToList();
        Assert.Contains(OperationValidator.Validate(null, operations), e => e.Field == "operations" && e.Code == "too_long");
    }

    // ---- The planner ----------------------------------------------------------------------------------------------

    [Fact]
    public void A_new_table_gets_the_helpers_once_system_columns_row_security_grants_and_the_owner_index()
    {
        var plan = Planned(SchemaDocument.Empty, Create("posts"), Column("posts", "title", "text", required: true), Create("tags"));

        var sql = plan.Statements;
        Assert.Single(sql, s => s.StartsWith("CREATE OR REPLACE FUNCTION \"prj_01h455vb4pex5vsknk084sn02q\".\"orvano_uuid_v7\"", StringComparison.Ordinal));
        Assert.Single(sql, s => s.StartsWith("CREATE OR REPLACE FUNCTION \"prj_01h455vb4pex5vsknk084sn02q\".\"orvano_set_updated_at\"", StringComparison.Ordinal));
        var create = Assert.Single(sql, s => s.StartsWith("CREATE TABLE \"prj_01h455vb4pex5vsknk084sn02q\".\"posts\"", StringComparison.Ordinal));
        Assert.Contains("\"id\" uuid", create, StringComparison.Ordinal);
        Assert.Contains("\"owner_id\" uuid", create, StringComparison.Ordinal);
        Assert.Contains(sql, s => s == "ALTER TABLE \"prj_01h455vb4pex5vsknk084sn02q\".\"posts\" ENABLE ROW LEVEL SECURITY");
        Assert.Contains(sql, s => s.Contains("TO \"prj_01h455vb4pex5vsknk084sn02q_api\"", StringComparison.Ordinal) && s.Contains("\"posts\"", StringComparison.Ordinal));
        Assert.Contains(sql, s => s.Contains("\"posts_owner_id_idx\"", StringComparison.Ordinal));
        Assert.DoesNotContain(sql, s => s.Contains("FORCE ROW LEVEL SECURITY", StringComparison.Ordinal));
        Assert.Equal(["posts", "tags"], plan.Tables);
        Assert.Empty(plan.Confirm);
        Assert.Equal(["id", "created_at", "updated_at", "owner_id", "title"], plan.Document.Find("posts")!.Columns.Select(c => c.Name));
    }

    [Fact]
    public void Planning_is_the_same_twice_so_apply_can_compare()
    {
        MigrationOperation[] operations = [Create("posts"), Column("posts", "status", "enum", values: ["draft", "live"], @default: "\"draft\"")];
        Assert.Equal(Planned(SchemaDocument.Empty, operations).Statements, Planned(SchemaDocument.Empty, operations).Statements);
    }

    [Fact]
    public void Drops_need_confirm_and_a_referenced_table_cannot_be_dropped_first()
    {
        var schema = Planned(SchemaDocument.Empty,
            Create("authors"), Create("posts"), Column("posts", "title", "text"), Column("posts", "author_id", "relation", references: "authors")).Document;

        var (refused, errors) = MigrationPlanner.Plan(schema, [new MigrationOperation { Type = "drop_table", Table = "authors" }], Target);
        Assert.Null(refused);
        Assert.Equal(("operations[0].table", "referenced"), errors.Select(e => (e.Field, e.Code)).Single());

        var plan = Planned(schema,
            new MigrationOperation { Type = "drop_column", Table = "posts", Column = "title" },
            new MigrationOperation { Type = "drop_column", Table = "posts", Column = "author_id" },
            new MigrationOperation { Type = "drop_table", Table = "authors" });
        Assert.Equal(["authors", "posts.author_id", "posts.title"], plan.Confirm);
        Assert.Equal(3, plan.Warnings.Count(w => w.Kind == "destructive"));
    }

    [Fact]
    public void A_drop_of_something_made_in_the_same_migration_needs_no_confirm() =>
        Assert.Empty(Planned(SchemaDocument.Empty, Create("posts"), Column("posts", "title", "text"),
            new MigrationOperation { Type = "drop_column", Table = "posts", Column = "title" }).Confirm);

    [Fact]
    public void Schema_errors_name_the_field_and_the_code()
    {
        var schema = Planned(SchemaDocument.Empty, Create("posts"), Column("posts", "title", "text")).Document;

        var (plan, errors) = MigrationPlanner.Plan(schema,
        [
            Create("posts"),
            Column("posts", "title", "text"),
            Column("nope", "a", "text"),
            Column("posts", "author_id", "relation", references: "authors"),
            Column("posts", "owner", "relation", references: "posts", onDelete: "set_null", required: true),
            new MigrationOperation { Type = "drop_column", Table = "posts", Column = "id" },
            new MigrationOperation { Type = "drop_index", Table = "posts", Index = "posts_owner_id_idx" },
            Create("posts_owner_id_idx"),
        ], Target);

        Assert.Null(plan);
        Assert.Equal([
            ("operations[0].table", "table_exists"), ("operations[1].column", "column_exists"), ("operations[2].table", "table_not_found"),
            ("operations[3].references", "relation_target_not_found"), ("operations[4].on_delete", "required_set_null"),
            ("operations[5].column", "system_column"), ("operations[6].index", "system_index"), ("operations[7].table", "name_conflict"),
        ], errors.Select(e => (e.Field, e.Code)));
    }

    [Fact]
    public void A_rename_moves_references_and_renames_what_it_generated()
    {
        var schema = Planned(SchemaDocument.Empty, Create("posts"), Create("comments"), Column("comments", "post_id", "relation", references: "posts")).Document;

        var plan = Planned(schema, new MigrationOperation { Type = "rename_table", Table = "posts", NewName = "articles" });

        Assert.Equal("articles", plan.Document.Find("comments")!.Columns.Single(c => c.Name == "post_id").References);
        Assert.Contains(plan.Statements, s => s.Contains("RENAME TO \"articles\"", StringComparison.Ordinal));
        Assert.Contains(plan.Statements, s => s.Contains("RENAME CONSTRAINT \"posts_pkey\" TO \"articles_pkey\"", StringComparison.Ordinal));
        Assert.Equal(["articles_owner_id_idx"], plan.Document.Find("articles")!.Indexes.Select(i => i.Name));
        Assert.Contains(plan.Warnings, w => w.Kind == "breaking");
    }

    [Fact]
    public void A_table_holds_at_most_100_columns_besides_the_system_ones()
    {
        var operations = new List<MigrationOperation> { Create("wide") };
        operations.AddRange(Enumerable.Range(0, 101).Select(i => Column("wide", $"c{i}", "text")));

        var (plan, errors) = MigrationPlanner.Plan(SchemaDocument.Empty, operations, Target);

        Assert.Null(plan);
        Assert.Equal(("operations[101].column", "limit_reached"), errors.Select(e => (e.Field, e.Code)).Single());
    }

    private static PlanResult Planned(SchemaDocument document, params MigrationOperation[] operations)
    {
        Assert.Empty(OperationValidator.Validate(null, operations));
        var (plan, errors) = MigrationPlanner.Plan(document, operations, Target);
        Assert.Empty(errors);
        return plan!;
    }

    private static MigrationOperation Create(string table) => new() { Type = "create_table", Table = table };

    private static MigrationOperation Column(string table, string column, string type, bool? required = null, string? @default = null,
        IReadOnlyList<string>? values = null, string? references = null, string? onDelete = null) => new()
        {
            Type = "add_column",
            Table = table,
            Column = column,
            ColumnType = type,
            Required = required,
            Default = @default is null ? null : Parse(@default),
            Values = values,
            References = references,
            OnDelete = onDelete,
        };

    private static ColumnType TypeOf(string name) =>
        ColumnTypes.TryParse(name, out var type) ? type : throw new ArgumentException($"No column type {name}.", nameof(name));

    // Spec 0094, AC-2 (review finding: `$` took a trailing newline, which the table's check then refused with a 500).
    [Theory]
    [InlineData("shop", true)]
    [InlineData("a", true)]
    [InlineData("shop\n", false)]
    [InlineData("Shop", false)]
    [InlineData("1shop", false)]
    [InlineData("", false)]
    public void A_database_name_matches_the_whole_text(string name, bool valid) => Assert.Equal(valid, DatabaseNames.IsName(name));

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}
