using Orvano.Modules.Database.Sql;

namespace Orvano.UnitTests;

/// <summary>
/// The SQL console's text checks, error detail and value cut (spec 0039): what passes as one query, what is refused
/// and why, the position in the caller's text, and a cut that never splits a surrogate pair (AC-8, AC-9, AC-12).
/// </summary>
public sealed class SqlConsoleUnitTests
{
    [Theory]
    [InlineData("SELECT 1", "SELECT 1")]
    [InlineData("  select 1 ;; \n", "  select 1")]
    [InlineData("SELECT 1 -- trailing", "SELECT 1")]
    [InlineData("SELECT 1 /* a /* nested */ comment */ ;", "SELECT 1")]
    [InlineData("SELECT 'a--b'", "SELECT 'a--b'")]
    [InlineData("SELECT 'it''s' -- x", "SELECT 'it''s'")]
    [InlineData("SELECT E'a\\'b' -- x", "SELECT E'a\\'b'")]
    [InlineData("SELECT \"we--ird\" FROM t", "SELECT \"we--ird\" FROM t")]
    [InlineData("SELECT $$--$$ ;", "SELECT $$--$$")]
    [InlineData("SELECT $tag$ ; $$ -- $tag$", "SELECT $tag$ ; $$ -- $tag$")]
    [InlineData("SELECT 1 -- one\r, 2", "SELECT 1 -- one\r, 2")]
    [InlineData("SELECT 1 -- one\r\n-- two\r", "SELECT 1")]
    [InlineData("-- lead\n(VALUES (1))", "-- lead\n(VALUES (1))")]
    public void Trailing_white_space_comments_and_semicolons_are_removed_and_nothing_else(string sql, string kept) // covers: AC-9
    {
        Assert.Equal(kept, SqlQueryText.TrimEnd(sql));
    }

    [Theory]
    [InlineData("SELECT 1", "SELECT")]
    [InlineData("/* x */ -- y\n ((with t as (select 1) select * from t))", "WITH")]
    [InlineData("-- y\rselect 1", "SELECT")]
    [InlineData("values (1)", "VALUES")]
    [InlineData("TABLE notes", "TABLE")]
    [InlineData("delete from notes", "DELETE")]
    [InlineData("éclair", null)]
    [InlineData("   ", null)]
    public void The_first_keyword_skips_comments_and_parentheses(string text, string? keyword) // covers: AC-9
    {
        Assert.Equal(keyword, SqlQueryText.FirstKeyword(text));
    }

    [Theory]
    [InlineData("", "The text holds no query.")]
    [InlineData("-- nothing", "The text holds no query.")]
    [InlineData(";;", "The text holds no query.")]
    [InlineData("SELECT 1; SELECT 2", "Only one statement can run here.")]
    [InlineData("SELECT ';'", "Only one statement can run here.")]
    [InlineData("INSERT INTO t VALUES (1)", "INSERT is not a query.")]
    [InlineData("COMMIT", "COMMIT is not a query.")]
    [InlineData("SET role = x", "SET is not a query.")]
    [InlineData("EXPLAIN ANALYZE SELECT 1", "EXPLAIN is not a query.")]
    [InlineData("( ( update t set a = 1", "UPDATE is not a query.")]
    public void Refusals_say_why(string sql, string refusal) // covers: AC-9
    {
        var (text, why) = SqlQueryText.Check(sql);
        Assert.Null(text);
        Assert.Equal(refusal, why);
    }

    [Fact]
    public void A_carriage_return_ends_a_line_comment_as_in_postgres() // covers: AC-9
    {
        Assert.Equal((null, "Only one statement can run here."), SqlQueryText.Check("SELECT 1 -- one\r; DELETE FROM notes"));
    }

    [Fact]
    public void A_very_long_first_word_is_cut_in_the_refusal() // covers: AC-9
    {
        var (_, why) = SqlQueryText.Check(new string('x', 500));
        Assert.Equal(new string('X', 30) + " is not a query.", why);
    }

    [Fact]
    public void The_position_is_counted_in_the_callers_text_and_left_out_inside_the_prefix() // covers: AC-12
    {
        var prefix = SqlRunner.CursorPrefix.Length;
        Assert.Equal("42703: column \"x\" does not exist (at character 8)", SqlRunner.Detail("42703", "column \"x\" does not exist", prefix + 8));
        Assert.Equal("42601: syntax error", SqlRunner.Detail("42601", "syntax error", prefix));
        Assert.Equal("42601: syntax error", SqlRunner.Detail("42601", "syntax error", 3));
        Assert.Equal("22012: division by zero", SqlRunner.Detail("22012", "division by zero", 0));
    }

    [Theory]
    [InlineData("abcdef", 3, 3)]
    [InlineData("ab", 3, 2)]
    [InlineData("a😀b", 2, 3)]
    [InlineData("😀😀", 1, 2)]
    [InlineData("a\uD83D", 2, 2)]
    [InlineData("", 5, 0)]
    public void The_cut_counts_code_points_and_keeps_pairs_whole(string text, int max, int kept) // covers: AC-8
    {
        Assert.Equal(kept, SqlRunner.CodePointCut(text, max));
    }
}
