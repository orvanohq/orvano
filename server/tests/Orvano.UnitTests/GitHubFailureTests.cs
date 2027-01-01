using System.Globalization;
using Orvano.Modules.GitHub.Client;

namespace Orvano.UnitTests;

/// <summary>Spec 0066, AC-11: how long a GitHub rate limit makes the caller wait.</summary>
public sealed class GitHubFailureTests
{
    private static GitHubReply Limited(string? retryAfter, string? remaining, int resetIn) =>
        new(403, null, """{"message":"You have exceeded a secondary rate limit."}""", retryAfter, remaining,
            (TimeProvider.System.GetUtcNow().ToUnixTimeSeconds() + resetIn).ToString(CultureInfo.InvariantCulture), null);

    [Theory]
    [InlineData("4999")]
    [InlineData(null)]
    public void A_secondary_limit_with_no_wait_named_takes_the_default(string? remaining)
    {
        var reply = Limited(null, remaining, 1800);
        Assert.True(GitHubFailures.IsRateLimit(reply));
        Assert.Equal(GitHubFailures.DefaultWait, GitHubFailures.Wait(reply, TimeProvider.System));
    }

    [Fact]
    public void A_spent_primary_limit_waits_for_its_reset() =>
        Assert.InRange(GitHubFailures.Wait(Limited(null, "0", 1800), TimeProvider.System).TotalSeconds, 1790, 1800);

    [Theory]
    [InlineData("0")]
    [InlineData("4999")]
    public void Retry_after_wins(string remaining) =>
        Assert.Equal(TimeSpan.FromSeconds(7), GitHubFailures.Wait(Limited("7", remaining, 1800), TimeProvider.System));
}
