using System.Text.Json;
using System.Text.Json.Nodes;
using Orvano.Modules.GitHub.Webhooks;

namespace Orvano.UnitTests;

/// <summary>Spec 0087, AC-4: the branch deletion and <c>pull_request</c> readers.</summary>
public sealed class GitHubRefParserTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(3);

    private static readonly string Sha = new('a', 40);

    private static readonly string Zeros = new('0', 40);

    private static JsonElement Body(JsonNode json) => JsonDocument.Parse(json.ToJsonString()).RootElement.Clone();

    private static JsonObject Repository(long id = 1001) => new() { ["id"] = id, ["full_name"] = "octo/shop", ["pushed_at"] = Now.ToUnixTimeSeconds() };

    private static JsonObject Deletion(string reference = "refs/heads/feature/x", string? after = null, bool deleted = true) => new()
    {
        ["ref"] = reference,
        ["before"] = Sha,
        ["after"] = after ?? Zeros,
        ["deleted"] = deleted,
        ["installation"] = new JsonObject { ["id"] = 55 },
        ["repository"] = Repository(),
    };

    private static JsonObject PullRequest(string action = "opened", JsonNode? headRepo = null, long baseRepoId = 1001, string? updatedAt = null, bool numberInPull = true)
    {
        var pull = new JsonObject
        {
            ["merged"] = false,
            ["updated_at"] = updatedAt ?? Now.ToString("O"),
            ["head"] = new JsonObject { ["ref"] = "feature/x", ["sha"] = Sha, ["repo"] = headRepo ?? new JsonObject { ["id"] = 1001, ["full_name"] = "octo/shop" } },
            ["base"] = new JsonObject { ["ref"] = "main", ["repo"] = new JsonObject { ["id"] = baseRepoId, ["full_name"] = "octo/shop" } },
        };
        if (numberInPull)
        {
            pull["number"] = 7;
        }

        return new JsonObject
        {
            ["action"] = action,
            ["number"] = 7,
            ["installation"] = new JsonObject { ["id"] = 55 },
            ["repository"] = Repository(),
            ["pull_request"] = pull,
        };
    }

    private static BranchDeletionReading ReadDeletion(JsonNode json) => RefParser.ReadBranchDeletion(Body(json), Guid.NewGuid(), Now, MaxAge);

    private static PullRequestReading ReadPull(JsonNode json) => RefParser.ReadPullRequest(Body(json), Guid.NewGuid(), Now, MaxAge);

    [Fact]
    public void A_branch_deletion_keeps_the_branch_with_its_slashes()
    {
        var reading = ReadDeletion(Deletion());
        Assert.Equal("branch_deleted", reading.Outcome);
        Assert.Equal("feature/x", reading.Deletion!.Branch);
        Assert.Equal(1001, reading.Deletion.RepositoryId);
        Assert.Equal(55, reading.Deletion.InstallationId);
    }

    [Fact]
    public void A_deletion_with_a_commit_after_or_a_tag_ref_is_ignored()
    {
        Assert.Equal("ignored", ReadDeletion(Deletion(after: Sha)).Outcome);
        Assert.Equal("ignored", ReadDeletion(Deletion(reference: "refs/tags/v1")).Outcome);
        Assert.Equal("ignored", ReadDeletion(Deletion(reference: "refs/heads/bad..name")).Outcome);
        Assert.Equal("invalid", ReadDeletion(Deletion(deleted: false)).Outcome);
    }

    [Fact]
    public void An_old_deletion_is_stale()
    {
        var body = Deletion();
        body["repository"]!["pushed_at"] = (Now - TimeSpan.FromDays(4)).ToUnixTimeSeconds();
        Assert.Equal("stale", ReadDeletion(body).Outcome);
    }

    [Fact]
    public void A_pull_request_from_the_same_repository_is_accepted()
    {
        var reading = ReadPull(PullRequest());
        Assert.Equal("accepted", reading.Outcome);
        Assert.False(reading.PullRequest!.FromFork);
        Assert.Equal((7, "feature/x", Sha, "opened"), (reading.PullRequest.Number, reading.PullRequest.HeadBranch, reading.PullRequest.HeadCommit, reading.PullRequest.Action));
    }

    [Fact]
    public void Another_head_repository_or_none_at_all_is_a_fork()
    {
        Assert.Equal("fork", ReadPull(PullRequest(headRepo: new JsonObject { ["id"] = 2002, ["full_name"] = "stranger/shop" })).Outcome);

        // A deleted fork's head repository is null: still a fork, never built.
        var deleted = PullRequest();
        deleted["pull_request"]!["head"]!["repo"] = null;
        var reading = ReadPull(deleted);
        Assert.Equal("fork", reading.Outcome);
        Assert.True(reading.PullRequest!.FromFork);

        var missing = PullRequest();
        ((JsonObject)missing["pull_request"]!["head"]!).Remove("repo");
        Assert.Equal("fork", ReadPull(missing).Outcome);
    }

    [Fact]
    public void A_base_repository_other_than_the_delivery_repository_is_invalid() =>
        Assert.Equal("invalid", ReadPull(PullRequest(baseRepoId: 9999)).Outcome);

    [Fact]
    public void Only_the_four_actions_are_read()
    {
        foreach (var action in new[] { "opened", "reopened", "synchronize", "closed" })
        {
            Assert.Equal("accepted", ReadPull(PullRequest(action)).Outcome);
        }

        foreach (var action in new[] { "edited", "labeled", "review_requested", "assigned" })
        {
            Assert.Equal("ignored", ReadPull(PullRequest(action)).Outcome);
        }
    }

    [Fact]
    public void The_number_falls_back_to_the_body_and_must_be_positive()
    {
        Assert.Equal(7, ReadPull(PullRequest(numberInPull: false)).PullRequest!.Number);

        var zero = PullRequest();
        zero["pull_request"]!["number"] = 0;
        Assert.Equal("invalid", ReadPull(zero).Outcome);
    }

    [Fact]
    public void A_bad_head_commit_or_branch_is_invalid()
    {
        var commit = PullRequest();
        commit["pull_request"]!["head"]!["sha"] = "not-a-sha";
        Assert.Equal("invalid", ReadPull(commit).Outcome);

        var branch = PullRequest();
        branch["pull_request"]!["head"]!["ref"] = "-bad";
        Assert.Equal("invalid", ReadPull(branch).Outcome);
    }

    [Fact]
    public void An_old_pull_request_event_is_stale() =>
        Assert.Equal("stale", ReadPull(PullRequest(updatedAt: (Now - TimeSpan.FromDays(4)).ToString("O"))).Outcome);

    [Fact]
    public void A_body_that_is_not_an_object_is_invalid()
    {
        Assert.Equal("invalid", RefParser.ReadPullRequest(JsonDocument.Parse("[]").RootElement, Guid.NewGuid(), Now, MaxAge).Outcome);
        Assert.Equal("invalid", RefParser.ReadBranchDeletion(JsonDocument.Parse("1").RootElement, Guid.NewGuid(), Now, MaxAge).Outcome);
    }
}
