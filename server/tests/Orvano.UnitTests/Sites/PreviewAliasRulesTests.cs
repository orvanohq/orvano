using Orvano.Modules.Sites.GitHub;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests.Sites;

/// <summary>Spec 0087: the alias label rule (AC-8) and the pull request comment body (AC-11).</summary>
public sealed class PreviewAliasRulesTests
{
    private static readonly Func<string, bool> Free = _ => false;

    [Theory]
    [InlineData("main", "main")]
    [InlineData("Feature/Login", "feature-login")]
    [InlineData("fix__the--bug", "fix-the-bug")]
    [InlineData("-lead-", "lead")]
    [InlineData("v1.2.3", "v1-2-3")]
    public void A_branch_label_is_its_slug(string branch, string label) => Assert.Equal(label, AliasLabels.ForBranch(branch, "blog", Free));

    [Theory]
    [InlineData("pr-12")]
    [InlineData("PR/12")]
    [InlineData("日本語")]
    public void A_slug_that_reads_as_a_pull_request_or_is_empty_takes_the_hash_form(string branch)
    {
        var label = AliasLabels.ForBranch(branch, "blog", Free)!;
        Assert.Matches("^(b|[a-z0-9-]+)-[0-9a-f]{6}$", label);
        Assert.DoesNotMatch("^pr-[0-9]+$", label);
        Assert.True(AliasLabels.IsValid(label));
    }

    [Fact]
    public void A_slug_that_reads_as_a_deployment_id_takes_the_hash_form()
    {
        var id = SiteDeploymentId.New().ToString()["sdp_".Length..];
        Assert.NotEqual(id, AliasLabels.ForBranch(id, "blog", Free));
    }

    [Fact]
    public void A_long_branch_is_cut_so_the_whole_label_fits_one_dns_label()
    {
        var site = new string('s', 30);
        var label = AliasLabels.ForBranch(new string('a', 80), site, Free)!;
        Assert.True((label + "--" + site).Length <= 63);
        Assert.True(AliasLabels.IsValid(label));
    }

    [Fact]
    public void A_taken_slug_takes_the_hash_form_and_a_taken_hash_gives_up()
    {
        var hashed = AliasLabels.ForBranch("Feature/Login", "blog", l => l == "feature-login");
        Assert.StartsWith("feature-login-", hashed, StringComparison.Ordinal);
        Assert.Null(AliasLabels.ForBranch("Feature/Login", "blog", _ => true));
    }

    [Fact]
    public void Two_branches_with_one_slug_get_different_labels()
    {
        var first = AliasLabels.ForBranch("a/b", "blog", Free)!;
        var second = AliasLabels.ForBranch("a.b", "blog", l => l == first);
        Assert.NotEqual(first, second);
    }

    [Theory]
    [InlineData("pr-1", true)]
    [InlineData("a", true)]
    [InlineData("a--b", false)]
    [InlineData("-a", false)]
    [InlineData("A", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void The_label_shape(string? label, bool valid) => Assert.Equal(valid, AliasLabels.IsValid(label));

    [Fact]
    public void The_comment_opens_with_the_marker_and_names_one_state()
    {
        var site = SiteId.New();
        var at = new DateTimeOffset(2026, 12, 14, 10, 30, 0, TimeSpan.Zero);
        var ready = CommentBody.Build(site, "blog", CommentState.Ready, "https://pr-7--blog.sites.example.com", "https://x--blog.sites.example.com",
            "0123456789abcdef", null, at);
        Assert.StartsWith(CommentBody.Marker(site), ready, StringComparison.Ordinal);
        Assert.Contains("`0123456`", ready, StringComparison.Ordinal);
        Assert.Contains("https://pr-7--blog.sites.example.com", ready, StringComparison.Ordinal);
        Assert.Contains("2026-12-14 10:30 UTC", ready, StringComparison.Ordinal);

        var failed = CommentBody.Build(site, "blog", CommentState.Failed, null, null, "0123456789abcdef", "source_unavailable", at);
        Assert.Contains("GitHub refused the download", failed, StringComparison.Ordinal);
        var closed = CommentBody.Build(site, "blog", CommentState.Closed, null, null, null, null, at);
        Assert.Contains("Closed", closed, StringComparison.Ordinal);
        Assert.DoesNotContain("http", closed, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_failure_reason_points_at_the_log() => Assert.Equal("see the deployment's log", CommentBody.Words("something_new"));
}
