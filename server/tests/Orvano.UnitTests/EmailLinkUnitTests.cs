using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Orvano.Contracts;
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The emailed link of spec 0018 (AC-8) and its token format, with no database.</summary>
public sealed class EmailLinkUnitTests
{
    private static readonly ProjectId Project = ProjectId.New();

    [Fact]
    public void A_token_has_the_ore_shape_parses_back_exactly_and_never_prints_itself()
    {
        var token = EmailToken.Generate();
        Assert.Matches("^ore_[0-9a-hjkmnp-tv-z]{48}$", token.Reveal());
        Assert.Equal("ore_[redacted]", token.ToString());
        Assert.True(EmailToken.TryParse(token.Reveal(), out var parsed));
        Assert.Equal(token.Hash, parsed.Hash);
        Assert.Equal(32, token.Hash.Length);
        Assert.NotEqual(token.Reveal(), EmailToken.Generate().Reveal());

        foreach (var bad in new[] { null, "", token.Reveal().ToUpperInvariant(), " " + token.Reveal(), "orr_" + token.Reveal()[4..], token.Reveal()[..^1], token.Reveal()[..^1] + "u" })
        {
            Assert.False(EmailToken.TryParse(bad, out _));
        }
    }

    [Fact]
    public void The_link_keeps_the_path_query_and_fragment_and_replaces_any_orvano_parameters()
    {
        var token = EmailToken.Generate();
        Assert.True(Build("https://app.example.com/a/b?x=1&orvano_token=old&y=%20z&orvano_action=evil#frag", token, out var link, out _));
        Assert.Equal($"https://app.example.com/a/b?x=1&y=%20z&orvano_token={token.Reveal()}&orvano_action=verify_email#frag", link);

        Assert.True(Build("https://app.example.com", token, out var bare, out _));
        Assert.Equal($"https://app.example.com/?orvano_token={token.Reveal()}&orvano_action=verify_email", bare);
    }

    [Theory]
    [InlineData("https://APP.Example.com/x", "https://app.example.com")]
    [InlineData("https://app.example.com:443/x", "https://app.example.com")]
    [InlineData("http://localhost:5173/x", "http://localhost:5173")]
    [InlineData("https://bücher.example/x", "https://xn--bcher-kva.example")]
    [InlineData("http://[::1]:8080/x", "http://[::1]:8080")]
    public void The_origin_is_compared_in_its_normal_form(string url, string origin)
    {
        Assert.True(RedirectLink.TryParse(url, out var uri, out _));
        Assert.Equal(origin, RedirectLink.OriginOf(uri));
    }

    [Theory]
    [InlineData(null, "invalid_format")]
    [InlineData("app.example.com/x", "invalid_format")]
    [InlineData("javascript:alert(1)", "invalid_format")]
    [InlineData("https://u@app.example.com/", "invalid_format")]
    [InlineData("https://app.example.com/\u0007", "invalid_format")]
    [InlineData("https://app.example.com./", "invalid_format")]
    public void A_bad_url_is_refused(string? url, string code)
    {
        Assert.False(Build(url, EmailToken.Generate(), out _, out var refusal));
        Assert.Equal(code, refusal.Code);
    }

    [Fact]
    public void A_url_or_a_link_over_2048_characters_is_too_long()
    {
        var token = EmailToken.Generate();
        Assert.False(Build("https://app.example.com/?q=" + new string('a', 2048), token, out _, out var raw));
        Assert.Equal("too_long", raw.Code);

        // Short enough itself, too long once the token is added.
        var near = "https://app.example.com/?q=" + new string('a', 2048 - 27 - 10);
        Assert.False(Build(near, token, out _, out var built));
        Assert.Equal("too_long", built.Code);
    }

    [Fact]
    public void An_origin_the_project_did_not_register_is_refused()
    {
        Assert.False(RedirectLink.TryBuild("https://evil.example.com/", new Directory(), Project, EmailToken.Generate(), "verify_email", out _, out var refusal));
        Assert.Equal("origin_not_registered", refusal.Code);
    }

    [Fact]
    public void An_app_scheme_is_refused_on_emailed_links_and_accepted_only_where_allowed()
    {
        // Spec 0025, AC-5: emailed links stay http and https; the OAuth start and callback take a registered app scheme.
        Assert.False(RedirectLink.TryBuild("com.example.app://auth", new Directory(), Project, EmailToken.Generate(), "verify_email", out _, out var emailed));
        Assert.Equal("invalid_format", emailed.Code);

        Assert.True(RedirectLink.TryBuild("Com.Example.App://auth/done?x=1#top", new Directory(), Project, EmailToken.Generate(), "oauth", out var link, out _, allowAppScheme: true));
        Assert.StartsWith("com.example.app://auth/done?x=1&orvano_token=ore_", link, StringComparison.Ordinal);
        Assert.EndsWith("&orvano_action=oauth#top", link, StringComparison.Ordinal);

        Assert.False(RedirectLink.TryCheck("com.other.app://auth", new Directory(), Project, out _, out var other, allowAppScheme: true));
        Assert.Equal("origin_not_registered", other.Code);
        foreach (var bad in new[] { "com.example.app:/auth", "com.example.app:auth", "com.example.app://", "com.example.app://user@auth" })
        {
            Assert.False(RedirectLink.TryCheck(bad, new Directory(), Project, out _, out var refusal, allowAppScheme: true));
            Assert.Equal("invalid_format", refusal.Code);
        }
    }

    private static bool Build(string? url, EmailToken token, [NotNullWhen(true)] out string? link, [NotNullWhen(false)] out LinkRefusal? refusal) =>
        RedirectLink.TryBuild(url, new Directory("https://app.example.com", "http://localhost:5173", "https://xn--bcher-kva.example", "http://[::1]:8080"),
            Project, token, "verify_email", out link, out refusal);

    private sealed class Directory(params string[] origins) : IProjectDirectory
    {
        public bool IsRegisteredWebOrigin(ProjectId projectId, string origin) => origins.Contains(origin, StringComparer.Ordinal);

        public bool IsRegisteredAppScheme(ProjectId projectId, string scheme) => string.Equals(scheme, "com.example.app", StringComparison.OrdinalIgnoreCase);

        public Task<ProjectSummary?> FindAsync(ProjectId projectId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ProjectSummary>> ListAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> HoldAsync(DbConnection connection, DbTransaction transaction, ProjectId projectId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
