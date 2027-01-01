using Orvano.Modules.Sites.Domains;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The domain checks a project may make a minute hold however many projects are counted (spec 0083, AC-5).</summary>
public sealed class VerifyRateTests
{
    private const int PastTheCap = 100_001;
    private static readonly DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_project_over_its_limit_stays_over_it_when_many_others_check_in_the_same_minute()
    {
        var rate = new VerifyRate();
        var project = ProjectId.New();
        Assert.True(rate.TryTake(project, Now, 1, out _));
        Assert.False(rate.TryTake(project, Now, 1, out _));

        Fill(rate, Now);

        Assert.False(rate.TryTake(project, Now, 1, out _));
    }

    [Fact]
    public void A_new_project_past_the_cap_is_counted_like_any_other()
    {
        var rate = new VerifyRate();
        Fill(rate, Now);

        var project = ProjectId.New();
        Assert.True(rate.TryTake(project, Now, 1, out _));
        Assert.False(rate.TryTake(project, Now, 1, out _));
    }

    [Fact]
    public void Past_the_cap_the_counts_of_earlier_minutes_go_and_those_of_this_one_stay()
    {
        var rate = new VerifyRate();
        Fill(rate, Now.AddMinutes(-1));
        var project = ProjectId.New();
        Assert.True(rate.TryTake(project, Now, 1, out _));
        Assert.Equal(1, rate.Tracked);

        Assert.False(rate.TryTake(project, Now, 1, out _));
    }

    private static void Fill(VerifyRate rate, DateTimeOffset at)
    {
        for (var i = 0; i < PastTheCap; i++)
        {
            rate.TryTake(ProjectId.New(), at, 1, out _);
        }
    }
}
