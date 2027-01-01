using System.Text;
using System.Text.Json;
using Orvano.Modules.GitHub.Webhooks;

namespace Orvano.UnitTests;

/// <summary>Spec 0066: the delivery signature check (AC-6) and the push reader (AC-7).</summary>
public sealed class GitHubWebhookUnitTests
{
    private const string Secret = "whsec_unit";

    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(1);

    private static readonly string Sha = new('a', 40);

    // ---- signature --------------------------------------------------------------------------------------------------

    [Fact]
    public void A_signature_over_the_exact_body_matches()
    {
        var body = Encoding.UTF8.GetBytes("""{"zen":"Keep it logically awesome."}""");
        var header = WebhookSignature.Sign(body, Secret);
        Assert.True(WebhookSignature.Matches(header, body, Secret));
        Assert.True(WebhookSignature.Matches(header.ToUpperInvariant().Replace("SHA256=", "sha256=", StringComparison.Ordinal), body, Secret));
    }

    [Fact]
    public void A_changed_body_or_secret_does_not_match()
    {
        var body = Encoding.UTF8.GetBytes("""{"a":1}""");
        var header = WebhookSignature.Sign(body, Secret);
        Assert.False(WebhookSignature.Matches(header, Encoding.UTF8.GetBytes("""{"a":2}"""), Secret));
        Assert.False(WebhookSignature.Matches(header, Encoding.UTF8.GetBytes("""{"a":1} """), Secret));
        Assert.False(WebhookSignature.Matches(header, body, Secret + "x"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sha1=0123456789abcdef0123456789abcdef01234567")]
    [InlineData("sha256=abc")]
    [InlineData("sha256=zz23456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData(" sha256=0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public void A_malformed_header_is_refused(string? header)
    {
        Assert.False(WebhookSignature.IsWellFormed(header));
        if (header is not null)
        {
            Assert.False(WebhookSignature.Matches(header, "{}"u8, Secret));
        }
    }

    // ---- push reader ------------------------------------------------------------------------------------------------

    private static JsonElement Body(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string PushJson(string reference = "refs/heads/main", string? after = null, string commits = """[{"added":["fn/a.js"],"modified":["README.md"],"removed":[]}]""",
        string extra = "", long pushedAt = 1_797_163_200) => $$"""
        {
          "ref": "{{reference}}",
          "after": "{{after ?? Sha}}",
          "installation": { "id": 77 },
          "repository": { "id": 9001, "full_name": "acme/api", "pushed_at": {{pushedAt}} },
          "commits": {{commits}}{{extra}}
        }
        """;

    private static PushReading Read(string json) => PushParser.Read(Body(json), Guid.NewGuid(), Now, MaxAge);

    [Fact]
    public void A_push_to_a_branch_is_read()
    {
        var reading = Read(PushJson());
        Assert.Equal("accepted", reading.Outcome);
        var push = reading.Push!;
        Assert.Equal(("acme/api", 9001L, 77L, "main", Sha), (push.Repository, push.RepositoryId, push.InstallationId, push.Branch, push.Commit));
        Assert.Equal(["README.md", "fn/a.js"], push.ChangedPaths!.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_branch_with_slashes_keeps_them() => Assert.Equal("release/2026.12", Read(PushJson("refs/heads/release/2026.12")).Push!.Branch);

    [Theory]
    [InlineData("refs/tags/v1.0.0")]
    [InlineData("refs/heads/")]
    [InlineData("refs/pull/1/head")]
    public void A_push_that_is_not_to_a_branch_is_ignored(string reference) => Assert.Equal("ignored", Read(PushJson(reference)).Outcome);

    [Fact]
    public void A_deleted_branch_is_ignored()
    {
        Assert.Equal("ignored", Read(PushJson(extra: """, "deleted": true""")).Outcome);
        Assert.Equal("ignored", Read(PushJson(after: new string('0', 40))).Outcome);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("ZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZ")]
    public void A_bad_commit_is_ignored(string after) => Assert.Equal("ignored", Read(PushJson(after: after)).Outcome);

    [Fact]
    public void A_push_older_than_the_window_is_stale() =>
        Assert.Equal("stale", Read(PushJson(pushedAt: (Now - TimeSpan.FromHours(2)).ToUnixTimeSeconds())).Outcome);

    [Fact]
    public void A_body_that_is_not_an_object_is_invalid() => Assert.Equal("invalid", PushParser.Read(Body("[]"), Guid.NewGuid(), Now, MaxAge).Outcome);

    [Fact]
    public void A_push_without_an_installation_is_ignored() =>
        Assert.Equal("ignored", Read(PushJson().Replace("\"installation\": { \"id\": 77 },", "", StringComparison.Ordinal)).Outcome);

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"added":"fn/a.js"}]""")]
    [InlineData("""[{"added":[1]}]""")]
    [InlineData("""[{"added":[]}]""")]
    [InlineData("""[{"added":["fn/a.js"]},{"added":[],"modified":[],"removed":[]}]""")]
    [InlineData("""[{},{"modified":["fn/a.js"]}]""")]
    [InlineData("""[{"added":["fn/a.js"]},{"message":"Merged the new assets","added":[]}]""")]
    [InlineData("""[{"added":["fn/a.js"]},{"message":"Add assets\n\nMerge branch 'assets'","added":[]}]""")]
    [InlineData("""[{"added":["fn/a.js"]},{"message":["Merge branch 'assets'"]}]""")]
    [InlineData("""[{"message":"Merge branch 'assets'","added":[],"modified":[],"removed":[]}]""")]
    public void Paths_that_cannot_be_trusted_are_unknown(string commits) => Assert.Null(Read(PushJson(commits: commits)).Push!.ChangedPaths);

    [Theory]
    [InlineData(""", "forced": true""")]
    [InlineData(""", "created": true""")]
    public void A_forced_or_new_branch_has_unknown_paths(string extra) => Assert.Null(Read(PushJson(extra: extra)).Push!.ChangedPaths);

    [Theory]
    [InlineData("Merge pull request #7 from acme/api")]
    [InlineData("Merge branch 'main' into feature")]
    [InlineData("Merge branches 'a' and 'b'")]
    [InlineData("Merge remote-tracking branch 'origin/main'")]
    [InlineData("Merge commit '0a1b2c3'")]
    [InlineData("Merge tag 'v1.0.0'")]
    public void A_merge_that_names_no_path_leaves_the_paths_of_the_commits_it_brings(string message) =>
        Assert.Equal(["fn/a.js"], Read(PushJson(commits: $$"""[{"added":["fn/a.js"]},{"message":"{{message}}","added":[],"modified":[],"removed":[]}]""")).Push!.ChangedPaths!);

    [Fact]
    public void Commits_that_each_name_a_path_give_their_union() =>
        Assert.Equal(["a", "b", "c"], Read(PushJson(commits: """[{"added":["a"]},{"modified":["b"],"added":[]},{"removed":["c","a"]}]""")).Push!.ChangedPaths!
            .Order(StringComparer.Ordinal));

    [Fact]
    public void Twenty_listed_commits_mean_unknown_paths()
    {
        var commits = "[" + string.Join(",", Enumerable.Repeat("""{"added":["x"]}""", PushParser.MaxListedCommits)) + "]";
        Assert.Null(Read(PushJson(commits: commits)).Push!.ChangedPaths);
        var fewer = "[" + string.Join(",", Enumerable.Repeat("""{"added":["x"]}""", PushParser.MaxListedCommits - 1)) + "]";
        Assert.NotNull(Read(PushJson(commits: fewer)).Push!.ChangedPaths);
    }
}
