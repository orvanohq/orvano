using System.Security.Cryptography;
using System.Text;
using Orvano.Contracts;
using Orvano.Modules.Database.Changes;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The pure parts of spec 0061: the reason and note rule, the plan digest and the server built title (AC-2, AC-3, AC-7, AC-21).</summary>
public sealed class ApprovalUnitTests
{
    private static readonly MigrationId Plan = MigrationId.From(Guid.Parse("01938a5e-0000-7000-8000-000000000001"));

    // ---- Reason and note -------------------------------------------------------------------------------------------

    // covers: AC-2, AC-7
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\n")]
    public void Left_out_or_blank_text_is_none(string? text)
    {
        Assert.Equal((null, null), ApprovalText.Check(text, "reason"));
    }

    // covers: AC-2, AC-7
    [Fact]
    public void Text_is_trimmed_and_may_hold_line_feeds()
    {
        Assert.Equal(("Drop it.\nIt is unused.", null), ApprovalText.Check("  Drop it.\nIt is unused.  ", "reason"));
    }

    // covers: AC-2, AC-7
    [Fact]
    public void Text_counts_its_length_after_trimming()
    {
        var full = new string('x', ApprovalText.MaxLength);
        Assert.Equal((full, null), ApprovalText.Check("   " + full + "   ", "note"));
        Assert.Equal((null, "note is at most 500 characters."), ApprovalText.Check(full + "y", "note"));
    }

    // covers: AC-2, AC-7
    [Theory]
    [InlineData("a\tb")]
    [InlineData("a\rb")]
    [InlineData("a\u0000b")]
    [InlineData("a\u001bb")]
    [InlineData("a\u0085b")]
    public void Control_characters_other_than_a_line_feed_are_refused(string text)
    {
        Assert.Equal((null, "reason may hold no control characters other than a line feed."), ApprovalText.Check(text, "reason"));
    }

    // ---- Digest ----------------------------------------------------------------------------------------------------

    // covers: AC-21
    [Fact]
    public void The_digest_is_the_sha256_of_the_documented_json_array()
    {
        const string Operations = """[{"type":"drop_column","table":"notes","column":"body"}]""";
        var digest = MigrationDigest.Of(Plan, 4, Operations, ["notes.body", "notes.a"], ["ALTER TABLE \"notes\" DROP COLUMN \"body\""]);

        // The confirm names sorted, every string escaped as Utf8JsonWriter does by default.
        var expected = "[\"orvano.migration.v1\",\"" + Plan + "\",4,"
            + "\"[{\\u0022type\\u0022:\\u0022drop_column\\u0022,\\u0022table\\u0022:\\u0022notes\\u0022,\\u0022column\\u0022:\\u0022body\\u0022}]\","
            + "[\"notes.a\",\"notes.body\"],"
            + "\"ALTER TABLE \\u0022notes\\u0022 DROP COLUMN \\u0022body\\u0022\"]";
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(expected)), digest);
    }

    // covers: AC-21
    [Fact]
    public void The_digest_ignores_the_order_of_confirm_names_and_nothing_else()
    {
        const string Operations = """[{"type":"drop_table","table":"a"},{"type":"drop_table","table":"b"}]""";
        string[] statements = ["DROP TABLE \"a\"", "DROP TABLE \"b\""];
        var digest = MigrationDigest.Of(Plan, 1, Operations, ["a", "b"], statements);

        Assert.Equal(digest, MigrationDigest.Of(Plan, 1, Operations, ["b", "a"], statements));
        Assert.NotEqual(digest, MigrationDigest.Of(MigrationId.New(), 1, Operations, ["a", "b"], statements));
        Assert.NotEqual(digest, MigrationDigest.Of(Plan, 2, Operations, ["a", "b"], statements));
        Assert.NotEqual(digest, MigrationDigest.Of(Plan, 1, Operations.Replace("\"b\"", "\"c\"", StringComparison.Ordinal), ["a", "b"], statements));
        Assert.NotEqual(digest, MigrationDigest.Of(Plan, 1, Operations, ["a"], statements));
        Assert.NotEqual(digest, MigrationDigest.Of(Plan, 1, Operations, ["a", "b"], [.. statements.Reverse()]));
        Assert.NotEqual(digest, MigrationDigest.Of(Plan, 1, Operations, ["a", "b"], [statements[0]]));

        // A statement moved into the Operations text cannot collide: each value is its own JSON string.
        Assert.NotEqual(MigrationDigest.Of(Plan, 1, "x", [], ["y"]), MigrationDigest.Of(Plan, 1, "x\",\"y", [], []));
        Assert.Equal(32, digest.Length);
    }

    // ---- Title -----------------------------------------------------------------------------------------------------

    private static MigrationOperation Op(string type, string table, string? column = null, string? newName = null, string? index = null) =>
        new() { Type = type, Table = table, Column = column, NewName = newName, Index = index };

    // covers: AC-3
    [Fact]
    public void The_title_leads_with_the_first_drop_then_the_first_rules_change_then_the_first_operation()
    {
        Assert.Equal("Drop column slug from posts and 2 more changes",
            MigrationTitles.Of([Op(OperationTypes.AddColumn, "posts", "title"), Op(OperationTypes.SetRules, "posts"), Op(OperationTypes.DropColumn, "posts", "slug")]));
        Assert.Equal("Change permission rules of posts and 1 more change",
            MigrationTitles.Of([Op(OperationTypes.AddColumn, "posts", "title"), Op(OperationTypes.SetRules, "posts")]));
        Assert.Equal("Add column title to posts", MigrationTitles.Of([Op(OperationTypes.AddColumn, "posts", "title")]));
        Assert.Equal("Empty migration", MigrationTitles.Of(Array.Empty<MigrationOperation>()));
    }

    // covers: AC-3
    [Theory]
    [InlineData(OperationTypes.CreateTable, "Create table posts")]
    [InlineData(OperationTypes.RenameTable, "Rename table posts to articles")]
    [InlineData(OperationTypes.DropTable, "Drop table posts")]
    [InlineData(OperationTypes.AddColumn, "Add column slug to posts")]
    [InlineData(OperationTypes.RenameColumn, "Rename column slug to articles in posts")]
    [InlineData(OperationTypes.AlterColumn, "Change column slug in posts")]
    [InlineData(OperationTypes.DropColumn, "Drop column slug from posts")]
    [InlineData(OperationTypes.CreateIndex, "Create an index on posts")]
    [InlineData(OperationTypes.DropIndex, "Drop index posts_slug_idx from posts")]
    [InlineData(OperationTypes.SetRules, "Change permission rules of posts")]
    public void Each_operation_has_a_plain_title(string type, string title)
    {
        Assert.Equal(title, MigrationTitles.Of(Op(type, "posts", "slug", "articles", "posts_slug_idx")));
    }

    // covers: AC-3
    [Fact]
    public void A_long_title_is_cut_to_300_characters_with_an_ellipsis()
    {
        var table = new string('t', 400);
        var title = MigrationTitles.Of([Op(OperationTypes.DropTable, table)]);
        Assert.Equal(MigrationTitles.MaxLength, title.Length);
        Assert.EndsWith("…", title, StringComparison.Ordinal);
        Assert.StartsWith("Drop table ttt", title, StringComparison.Ordinal);
    }

    // ---- Void reasons ----------------------------------------------------------------------------------------------

    // covers: AC-9, AC-10
    [Fact]
    public void Every_void_reason_is_a_distinct_snake_case_word()
    {
        Assert.Equal(11, ApprovalVoidReasons.All.Count);
        Assert.Equal(ApprovalVoidReasons.All.Count, ApprovalVoidReasons.All.Distinct(StringComparer.Ordinal).Count());
        Assert.All(ApprovalVoidReasons.All, reason => Assert.Matches("^[a-z]+(_[a-z]+)*$", reason));
    }
}
