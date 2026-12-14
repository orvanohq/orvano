using System.Text.Json.Nodes;
using Orvano.Contracts;
using Orvano.Modules.Database.Schema;
using Orvano.Modules.Database.Types;

namespace Orvano.UnitTests.Types;

/// <summary>
/// The name rules, the kinds and the escaping of <c>orvano types</c> (spec 0036, AC-2, AC-3, AC-4, AC-6); the goldens cover
/// whole files.
/// </summary>
public sealed class TypesUnitTests
{
    [Theory]
    [InlineData("posts", "post")]
    [InlineData("categories", "category")]
    [InlineData("ties", "ty")]
    [InlineData("ies", "ie")]
    [InlineData("classes", "class")]
    [InlineData("boxes", "box")]
    [InlineData("matches", "match")]
    [InlineData("wishes", "wish")]
    [InlineData("buzzes", "buzz")]
    [InlineData("statuses", "status")]
    [InlineData("buses", "bus")]
    [InlineData("houses", "house")]
    [InlineData("glass", "glass")]
    [InlineData("status", "status")]
    [InlineData("analysis", "analysis")]
    [InlineData("news", "new")]
    [InlineData("s", "s")]
    [InlineData("data", "data")]
    public void Singular_follows_the_rule_list(string word, string singular) // covers: AC-3
    {
        Assert.Equal(singular, TypeNames.Singular(word));
    }

    [Theory]
    [InlineData("blog_posts", true, "BlogPost")]
    [InlineData("blog_posts", false, "BlogPosts")]
    [InlineData("a__b", false, "AB")]
    [InlineData("_x_", false, "X")]
    [InlineData("v2_items", true, "V2Item")]
    public void Pascal_joins_words_and_makes_the_last_singular(string name, bool singular, string pascal) // covers: AC-3
    {
        Assert.Equal(pascal, TypeNames.Pascal(name, singular));
    }

    [Theory]
    [InlineData("created_at", "createdAt")]
    [InlineData("a_b", "aB")]
    [InlineData("a__b", "aB")]
    [InlineData("class", "class")]
    public void Camel_lowers_the_first_word(string name, string camel) // covers: AC-3
    {
        Assert.Equal(camel, TypeNames.Camel(name));
    }

    [Theory]
    [InlineData("draft", "draft")]
    [InlineData("in review", "inReview")]
    [InlineData("In Progress", "inProgress")]
    [InlineData("2024", "v2024")]
    [InlineData("", "empty")]
    [InlineData("--", "empty")]
    [InlineData("é-x", "x")]
    [InlineData("a-b", "aB")]
    public void Enum_members_use_letter_and_digit_runs(string value, string member) // covers: AC-6
    {
        Assert.Equal(member, TypeNames.EnumMember(value));
    }

    [Fact]
    public void Claiming_suffixes_a_reserved_member_and_numbers_a_repeat() // covers: AC-3
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        Assert.Equal("is$", TypeNames.ClaimMember("is", TypeNames.RowMembers, taken));
        Assert.Equal("hashCode$", TypeNames.ClaimMember("hashCode", TypeNames.RowMembers, taken));
        Assert.Equal("toJson$", TypeNames.ClaimMember("toJson", TypeNames.RowMembers, taken));
        Assert.Equal("aB", TypeNames.ClaimMember("aB", TypeNames.RowMembers, taken));
        Assert.Equal("aB2", TypeNames.ClaimMember("aB", TypeNames.RowMembers, taken));
        Assert.Equal("int$", TypeNames.ClaimMember("int", TypeNames.RowMembers, taken));
        Assert.Equal("clear$", TypeNames.ClaimMember("clear", TypeNames.WriteMembers, new HashSet<string>(StringComparer.Ordinal)));
        Assert.Equal("clear", TypeNames.ClaimMember("clear", TypeNames.RowMembers, new HashSet<string>(StringComparer.Ordinal)));
        Assert.Equal("name$", TypeNames.ClaimMember("name", TypeNames.TableMembers, new HashSet<string>(StringComparer.Ordinal)));
    }

    [Fact]
    public void A_table_whose_name_clashes_takes_the_row_suffix_or_a_number() // covers: AC-3
    {
        var model = TypeModel.Build(1, Document(
            Table("post_inserts"),
            Table("posts"),
            Table("events"),
            Table("rows"),
            Table("row_rows")));
        var names = model.Tables.ToDictionary(t => t.Name);

        // post_inserts sorts first and takes PostInsert, so posts' insert class is numbered.
        Assert.Equal(("PostInsert", "PostInsertInsert"), (names["post_inserts"].Row, names["post_inserts"].Insert));
        Assert.Equal(("Post", "PostInsert2", "PostUpdate"), (names["posts"].Row, names["posts"].Insert, names["posts"].Update));
        // Event is a built in name, so events takes the Row suffix.
        Assert.Equal(("EventsRow", "EventsRowInsert", "EventsTable"), (names["events"].Row, names["events"].Insert, names["events"].TableClass));
        // Row is a Flutter name and RowsRow is free.
        Assert.Equal("RowsRow", names["rows"].Row);
        Assert.Equal("RowRow", names["row_rows"].Row);
    }

    [Fact]
    public void Kinds_follow_the_column_type_and_system_columns() // covers: AC-4
    {
        var model = TypeModel.Build(1, Document(
            Table("authors"),
            Table("posts",
                Column("title", "text", required: true),
                Column("views", "integer", required: true, @default: 0),
                Column("author_id", "relation", references: "authors"),
                Column("gone_id", "relation", references: "missing"),
                Column("author", "text"))));
        var columns = model.Tables.Single(t => t.Name == "posts").Columns.ToDictionary(c => c.Name);

        Assert.Equal(TypeKind.Id, columns["id"].Kind);
        Assert.Equal(TypeKind.OwnerId, columns["owner_id"].Kind);
        Assert.Equal(TypeKind.Datetime, columns["created_at"].Kind);
        Assert.Equal(TypeKind.Relation, columns["author_id"].Kind);
        Assert.Equal(TypeKind.Id, columns["gone_id"].Kind);
        Assert.True(columns["title"].InsertRequired);
        Assert.False(columns["views"].InsertRequired);
        Assert.False(columns["owner_id"].InsertRequired);
        Assert.True(columns["owner_id"].Insertable);
        Assert.False(columns["created_at"].Insertable);
        // author_id cannot expand: its key, author, is a column of the table.
        Assert.Null(columns["author_id"].Expansion);
    }

    [Theory]
    [InlineData("plain", "\"plain\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData("a\\b", "\"a\\\\b\"")]
    [InlineData("line\nbreak\ttab\r", "\"line\\nbreak\\ttab\\r\"")]
    [InlineData("é", "\"é\"")]
    [InlineData("${x}", "\"${x}\"")]
    public void Typescript_strings_are_double_quoted_and_escaped(string value, string literal) // covers: AC-6
    {
        Assert.Equal(literal, TypeStrings.Ts(value));
    }

    [Theory]
    [InlineData("plain", "'plain'")]
    [InlineData("it's", "'it\\'s'")]
    [InlineData("${x} $y", "'\\${x} \\$y'")]
    [InlineData("a\\b", "'a\\\\b'")]
    [InlineData("line\nbreak", "'line\\nbreak'")]
    [InlineData("é", "'é'")]
    public void Dart_strings_are_single_quoted_and_escaped(string value, string literal) // covers: AC-6
    {
        Assert.Equal(literal, TypeStrings.Dart(value));
    }

    [Theory]
    [InlineData("plain", "\"plain\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData("a\\b", "\"a\\\\b\"")]
    [InlineData("line\nbreak\ttab\r", "\"line\\u000abreak\\u0009tab\\u000d\"")]
    [InlineData("é {x} $y", "\"é {x} $y\"")]
    public void Csharp_strings_are_double_quoted_and_escaped(string value, string literal) // covers: spec 0073 AC-11
    {
        Assert.Equal(literal, TypeStrings.CSharp(value));
    }

    [Fact]
    public void Line_separators_controls_and_lone_surrogates_are_escaped() // covers: AC-6
    {
        var hostile = string.Concat("a", (char)0x2028, "b", (char)0x2029, (char)0x01, (char)0xD800, (char)0x85);
        Assert.Equal("\"a\\u2028b\\u2029\\u0001\\ud800\\u0085\"", TypeStrings.Ts(hostile));
        Assert.Equal("'a\\u{2028}b\\u{2029}\\u{1}\\u{d800}\\u{85}'", TypeStrings.Dart(hostile));
        Assert.Equal("\"a\\u2028b\\u2029\\u0001\\ud800\\u0085\"", TypeStrings.CSharp(hostile));
    }

    [Fact]
    public void An_empty_schema_writes_a_file_with_no_table() // covers: AC-2
    {
        var ts = SchemaTypes.Generate(0, SchemaDocument.Empty, TypesLanguage.TypeScript);
        var dart = SchemaTypes.Generate(0, SchemaDocument.Empty, TypesLanguage.Dart);

        Assert.Equal("orvano-types.ts", ts.FileName);
        Assert.Contains("  tables: {};", ts.Content, StringComparison.Ordinal);
        Assert.Equal("orvano_types.dart", dart.FileName);
        Assert.Contains("abstract final class Tables {}", dart.Content, StringComparison.Ordinal);
        Assert.StartsWith("// Generated by `orvano types --lang dart` (format 1) from schema version 0.", dart.Content, StringComparison.Ordinal);

        var cs = SchemaTypes.Generate(0, SchemaDocument.Empty, TypesLanguage.CSharp);
        Assert.Equal("OrvanoTypes.cs", cs.FileName);
        Assert.Contains("public static class Tables\n{\n}\n", cs.Content, StringComparison.Ordinal);
        Assert.StartsWith("// Generated by `orvano types --lang cs` (format 1) from schema version 0.", cs.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void Csharp_members_take_reserved_names_with_an_underscore_and_repeats_with_a_number() // covers: spec 0073 AC-11
    {
        var content = SchemaTypes.Generate(1, TypesGoldenTests.Fixture(), TypesLanguage.CSharp).Content;

        // categories.category would equal its row type Category; rows.a_b and rows.a__b both give AB.
        Assert.Contains("public string? Category_ { get; init; }", content, StringComparison.Ordinal);
        Assert.Contains("public string? AB { get; init; }", content, StringComparison.Ordinal);
        Assert.Contains("public string? AB2 { get; init; }", content, StringComparison.Ordinal);
        // An enum's own Value and Values, and a value with no letters.
        Assert.Contains("StatusTag Value_ { get; } = new(\"value\");", content, StringComparison.Ordinal);
        Assert.Contains("StatusTag Values_ { get; } = new(\"values\");", content, StringComparison.Ordinal);
        Assert.Contains("StatusTag V2024 { get; } = new(\"2024\");", content, StringComparison.Ordinal);
        // Every outside type is global:: qualified, so the System and JsonObject rows shadow nothing.
        Assert.Contains("public sealed record System\n", content, StringComparison.Ordinal);
        Assert.Contains("public sealed record JsonObject\n", content, StringComparison.Ordinal);
        Assert.DoesNotContain(" JsonNode", content, StringComparison.Ordinal);
        Assert.DoesNotContain("(JsonObject json", content, StringComparison.Ordinal);
        Assert.DoesNotContain("using ", content, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_a_schema_with_a_file_column_declares_OrvanoFileLink() // covers: spec 0051 AC-15, spec 0036 AC-16
    {
        // A project without file columns keeps the output it had before spec 0051, so committed types stay equal.
        var plain = SchemaTypes.Generate(1, Document(Table("notes", Column("title", "text"))), TypesLanguage.TypeScript);
        Assert.DoesNotContain("OrvanoFileLink", plain.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("OrvanoFileLink", SchemaTypes.Generate(0, SchemaDocument.Empty, TypesLanguage.TypeScript).Content, StringComparison.Ordinal);

        var withFile = SchemaTypes.Generate(1, TypesGoldenTests.Fixture(), TypesLanguage.TypeScript);
        Assert.Contains("export type OrvanoFileLink = { id: string; url: string | null; expires_at: string | null };", withFile.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void A_schema_at_the_limits_still_answers_one_file() // covers: AC-2
    {
        // Spec 0028's limits: 500 tables of 104 columns (4 system plus 100 of the app's).
        var tables = Enumerable.Range(0, 500)
            .Select(t => Table($"table_{t:D3}", [.. Enumerable.Range(0, 100).Select(c => Column($"column_{c:D3}", c % 2 == 0 ? "text" : "integer"))]))
            .ToArray();
        var document = Document(tables);

        foreach (var language in new[] { TypesLanguage.TypeScript, TypesLanguage.Dart, TypesLanguage.CSharp })
        {
            var types = SchemaTypes.Generate(9, document, language);
            Assert.Equal(types.Content, SchemaTypes.Generate(9, document, language).Content);
            Assert.Contains(language == TypesLanguage.TypeScript ? "table_499" : "Table499 ", types.Content, StringComparison.Ordinal);
            Assert.Contains(language switch
            {
                TypesLanguage.TypeScript => "column_099",
                TypesLanguage.Dart => "column099",
                _ => "Column099",
            }, types.Content, StringComparison.Ordinal);
        }
    }

    private static SchemaDocument Document(params JsonObject[] tables) =>
        SchemaDocument.FromJson(new JsonObject { ["tables"] = new JsonArray(tables) }.ToJsonString());

    private static JsonObject Table(string name, params JsonObject[] columns) => new()
    {
        ["name"] = name,
        ["columns"] = new JsonArray([
            Column("id", "uuid", required: true, system: true),
            Column("created_at", "datetime", required: true, @default: "now", system: true),
            Column("updated_at", "datetime", required: true, @default: "now", system: true),
            Column("owner_id", "uuid", system: true),
            .. columns,
        ]),
    };

    private static JsonObject Column(string name, string type, bool required = false, JsonNode? @default = null, string? references = null,
        bool system = false) => new()
        {
            ["name"] = name,
            ["type"] = type,
            ["required"] = required,
            ["default"] = @default,
            ["values"] = null,
            ["references"] = references,
            ["on_delete"] = references is null ? null : "set_null",
            ["system"] = system,
        };
}
