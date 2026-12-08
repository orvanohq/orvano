using Orvano.Contracts;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.Users.Admin;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The pure rules of spec 0027: the label format, the list filters and the claims JSON.</summary>
public sealed class UserAdminUnitTests
{
    // covers: AC-4 (the format)
    [Theory]
    [InlineData("pro", true)]
    [InlineData("a", true)]
    [InlineData("0day", true)]
    [InlineData("beta_tester-2", true)]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456789", true)]
    [InlineData("abcdefghijklmnopqrstuvwxyz01234567890", false)]
    [InlineData("Pro", false)]
    [InlineData("_pro", false)]
    [InlineData("-pro", false)]
    [InlineData("a b", false)]
    [InlineData("", false)]
    [InlineData("pro\n", false)]
    [InlineData("prö", false)]
    [InlineData(null, false)]
    public void A_label_is_a_lowercase_slug_of_1_to_36_characters(string? label, bool valid) => Assert.Equal(valid, UserLabels.IsValid(label));

    // covers: AC-4 (dedupe, sort, the codes)
    [Fact]
    public void Labels_are_deduplicated_and_sorted_and_each_rule_has_its_code()
    {
        Assert.True(UserLabels.TryNormalize(["pro", "admin", "pro", "beta"], "labels", out var set, out _));
        Assert.Equal(["admin", "beta", "pro"], set);

        Assert.False(UserLabels.TryNormalize(["pro", "Pro"], "labels", out _, out var upper));
        Assert.Equal(("labels", "invalid_label"), (upper.Field, upper.Code));
        Assert.Contains("index 1", upper.Detail, StringComparison.Ordinal);
        Assert.Contains("'Pro'", upper.Detail, StringComparison.Ordinal);

        Assert.False(UserLabels.TryNormalize(["pro", null], "labels", out _, out var nullEntry));
        Assert.Equal("invalid_label", nullEntry.Code);

        var twentyOne = Enumerable.Range(0, 21).Select(i => (string?)$"l{i}").ToList();
        Assert.False(UserLabels.TryNormalize(twentyOne, "labels", out _, out var many));
        Assert.Equal("too_many_labels", many.Code);

        // Twenty different labels after removing duplicates is fine.
        var twenty = Enumerable.Range(0, 20).Select(i => (string?)$"l{i}").Concat(["l0", "l1"]).ToList();
        Assert.True(UserLabels.TryNormalize(twenty, "labels", out var kept, out _));
        Assert.Equal(20, kept.Count);
        Assert.True(UserLabels.TryNormalize([], "labels", out var none, out _));
        Assert.Empty(none);
    }

    // covers: AC-1 (the filters)
    [Fact]
    public void The_list_filters_read_an_id_an_email_part_a_label_and_blocked_and_refuse_bad_values()
    {
        var id = UserId.New();
        Assert.True(UserListFilter.TryRead($"  {id} ", null, null, out var byId, out _));
        Assert.Equal(id, byId.UserId);
        Assert.Null(byId.EmailPart);

        Assert.True(UserListFilter.TryRead(" ＡＤＡ@Example ", "pro", "true", out var byEmail, out _));
        Assert.Equal("ada@example", byEmail.EmailPart);
        Assert.Equal("pro", byEmail.Label);
        Assert.True(byEmail.Blocked);

        Assert.True(UserListFilter.TryRead("   ", null, "false", out var blank, out _));
        Assert.Null(blank.EmailPart);
        Assert.False(blank.Blocked);

        Assert.False(UserListFilter.TryRead(new string('a', 255), null, null, out _, out _));
        Assert.False(UserListFilter.TryRead(null, "Pro", null, out _, out _));
        Assert.False(UserListFilter.TryRead(null, null, "yes", out _, out _));
    }

    // covers: AC-11 (the claims JSON)
    [Fact]
    public void End_user_claims_render_with_the_token_names()
    {
        var user = UserId.New();
        var session = UserSessionId.New();
        Assert.Equal($$"""{"sub":"{{user}}","sid":"{{session}}","labels":["admin","pro"]}""", new EndUserClaims(user, session, ["admin", "pro"]).ToClaimsJson());
        Assert.Equal($$"""{"sub":"{{user}}","sid":"{{session}}","labels":[]}""", new EndUserClaims(user, session, []).ToClaimsJson());
    }
}
