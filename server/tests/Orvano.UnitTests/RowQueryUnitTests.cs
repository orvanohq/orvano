using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Database.Rows;
using Orvano.Wire.Errors;

namespace Orvano.UnitTests;

/// <summary>
/// The hand written query parsers of spec 0032 ("Query grammar"): what they accept, and that anything which is not a
/// lowercase name or a value never comes out as one (AC-9, AC-11, AC-14, AC-22).
/// </summary>
public sealed class RowQueryUnitTests
{
    private static FieldError Refusal(Action parse)
    {
        var e = Assert.Throws<ApiException>(parse);
        Assert.Equal("request.validation_failed", e.Definition.Code);
        return Assert.Single(e.Errors!);
    }

    // ---- filter ---------------------------------------------------------------------------------------------------

    [Fact]
    public void A_filter_reads_conditions_joined_by_commas_in_order() // covers: AC-9
    {
        var conditions = RowQuery.ParseFilter("published.eq.true,price.gte.10,title.contains.he llo,deleted_at.is_null.true");

        Assert.Equal(["published", "price", "title", "deleted_at"], conditions.Select(c => c.Column));
        Assert.Equal([FilterOp.Eq, FilterOp.Gte, FilterOp.Contains, FilterOp.IsNull], conditions.Select(c => c.Op));
        Assert.Equal(["true", "10", "he llo", "true"], conditions.Select(c => Assert.Single(c.Values)));
        Assert.Equal([0, 1, 2, 3], conditions.Select(c => c.Index));
    }

    [Fact]
    public void An_in_list_keeps_quoted_values_whole_with_their_escapes() // covers: AC-9
    {
        var condition = Assert.Single(RowQuery.ParseFilter("""tag.in.(a,"b,c","say \"hi\"","back\\slash","",x)"""));

        Assert.Equal(FilterOp.In, condition.Op);
        Assert.Equal(["a", "b,c", "say \"hi\"", "back\\slash", "", "x"], condition.Values);
    }

    [Fact]
    public void A_quoted_value_carries_sql_text_as_plain_data() // covers: AC-17
    {
        var condition = Assert.Single(RowQuery.ParseFilter("""title.eq."'; DROP TABLE posts; --" """.TrimEnd()));

        Assert.Equal("title", condition.Column);
        Assert.Equal("'; DROP TABLE posts; --", Assert.Single(condition.Values));
    }

    [Theory] // covers: AC-9, AC-17
    [InlineData("Title.eq.x")]
    [InlineData("ti-tle.eq.x")]
    [InlineData("\"title\".eq.x")]
    [InlineData("title;drop.eq.x")]
    [InlineData("1title.eq.x")]
    [InlineData(".eq.x")]
    [InlineData("title.EQ.x")]
    [InlineData("title.like.x")]
    [InlineData("title.eq")]
    [InlineData("title.eq.")]
    [InlineData("title.eq.a(b")]
    [InlineData("title.eq.a\"b")]
    [InlineData("title.eq.\"open")]
    [InlineData("title.eq.\"bad \\escape\"")]
    [InlineData("title.in.(a,b")]
    [InlineData("title.in.a,b")]
    [InlineData("title.eq.x,")]
    [InlineData("title.eq.x,,price.eq.1")]
    [InlineData("")]
    public void A_malformed_filter_is_refused_on_filter(string filter) =>
        Assert.Equal(("query", "filter", "invalid_value"), Refusal(() => RowQuery.ParseFilter(filter)) is var f ? (f.In, f.Field, f.Code) : default);

    [Fact]
    public void A_name_longer_than_63_characters_is_refused() // covers: AC-9
    {
        Refusal(() => RowQuery.ParseFilter(new string('a', 64) + ".eq.x"));
        Assert.Single(RowQuery.ParseFilter(new string('a', 63) + ".eq.x"));
    }

    [Fact]
    public void Filter_limits_hold_at_their_edges() // covers: AC-22
    {
        Assert.Equal(20, RowQuery.ParseFilter(string.Join(",", Enumerable.Repeat("n.eq.1", 20))).Count);
        Assert.Equal(("filter", "too_long"), Refusal(() => RowQuery.ParseFilter(string.Join(",", Enumerable.Repeat("n.eq.1", 21)))) is var a ? (a.Field, a.Code) : default);

        Assert.Equal(100, Assert.Single(RowQuery.ParseFilter("n.in.(" + string.Join(",", Enumerable.Range(0, 100)) + ")")).Values.Count);
        Assert.Equal(("filter[0]", "too_long"), Refusal(() => RowQuery.ParseFilter("n.in.(" + string.Join(",", Enumerable.Range(0, 101)) + ")")) is var b ? (b.Field, b.Code) : default);

        var longest = "t.eq." + new string('x', RowQuery.MaxFilterLength - 5);
        Assert.Single(RowQuery.ParseFilter(longest));
        Assert.Equal("too_long", Refusal(() => RowQuery.ParseFilter(longest + "x")).Code);
    }

    // ---- sort -----------------------------------------------------------------------------------------------------

    [Fact]
    public void Sort_reads_up_to_three_keys_with_a_leading_minus_for_descending() // covers: AC-11
    {
        var keys = RowQuery.ParseSort("-created_at,title,-n");

        Assert.Equal([("created_at", true), ("title", false), ("n", true)], keys.Select(k => (k.Column, k.Descending)));
        Assert.Equal(("sort[3]", "too_long"), Refusal(() => RowQuery.ParseSort("a,b,c,d")) is var f ? (f.Field, f.Code) : default);
    }

    [Theory] // covers: AC-11, AC-17
    [InlineData("")]
    [InlineData("-")]
    [InlineData("--title")]
    [InlineData("+title")]
    [InlineData("title desc")]
    [InlineData("title;drop table posts")]
    [InlineData("title,")]
    [InlineData("Title")]
    public void A_malformed_sort_is_refused_on_sort(string sort) =>
        Assert.Equal(("sort", "invalid_value"), Refusal(() => RowQuery.ParseSort(sort)) is var f ? (f.Field, f.Code) : default);

    // ---- select ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Select_reads_columns_star_and_keyed_expansions_in_order() // covers: AC-14
    {
        var items = RowQuery.ParseSelect("id,*,author_id(name,*),writer:author_id(id)");

        Assert.Equal(4, items.Count);
        Assert.Equal(("id", false, null), (items[0].Column, items[0].Star, items[0].Fields));
        Assert.True(items[1].Star);
        Assert.Equal(("author_id", (string?)null), (items[2].Column, items[2].Key));
        Assert.Equal(["name", "*"], items[2].Fields!);
        Assert.Equal(("author_id", "writer"), (items[3].Column, items[3].Key));
        Assert.Equal(["id"], items[3].Fields!);
    }

    [Theory] // covers: AC-14, AC-17
    [InlineData("")]
    [InlineData("author_id(owner_id(name))")]
    [InlineData("author_id(name")]
    [InlineData("author_id()")]
    [InlineData("writer:author_id")]
    [InlineData("title,")]
    [InlineData("title as t")]
    [InlineData("title\"--")]
    [InlineData("Title")]
    public void A_malformed_select_is_refused_on_select(string select) =>
        Assert.Equal(("select", "invalid_value"), Refusal(() => RowQuery.ParseSelect(select)) is var f ? (f.Field, f.Code) : default);

    [Fact]
    public void Select_is_at_most_2048_characters() // covers: AC-22
    {
        var longest = string.Join(",", Enumerable.Repeat("abcdefghi", 204)) + ",abcdefgh";
        Assert.Equal(RowQuery.MaxSelectLength, longest.Length);
        Assert.Equal(205, RowQuery.ParseSelect(longest).Count);
        Assert.Equal(("select", "too_long"), Refusal(() => RowQuery.ParseSelect(longest + "c")) is var f ? (f.Field, f.Code) : default);
    }
}
