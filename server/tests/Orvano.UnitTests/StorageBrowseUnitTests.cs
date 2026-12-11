using Orvano.Modules.Storage.Files;

namespace Orvano.UnitTests;

/// <summary>The thumbnail expiry of <c>bucket_file.browse</c> (spec 0052, AC-4).</summary>
public sealed class StorageBrowseUnitTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_123);

    [Theory]
    [InlineData(3600, 1_800_003_600)] // 1_800_003_723 rounded down to 5 minutes
    [InlineData(600, 1_800_000_600)] // 10 minutes is the smallest lifetime that rounds
    [InlineData(599, 1_800_000_722)] // below 10 minutes, never rounded
    [InlineData(60, 1_800_000_183)]
    public void The_expiry_rounds_down_to_5_minutes_only_for_lifetimes_of_10_minutes_or_more(int lifetimeSeconds, long expected) =>
        Assert.Equal(expected, FileBrowse.ThumbnailExpiry(Now, TimeSpan.FromSeconds(lifetimeSeconds)));

    [Fact]
    public void A_rounded_expiry_never_falls_below_half_the_lifetime()
    {
        for (var second = 0; second < 300; second++)
        {
            var now = Now.AddSeconds(second);
            var expires = FileBrowse.ThumbnailExpiry(now, TimeSpan.FromMinutes(10));
            Assert.InRange(expires - now.ToUnixTimeSeconds(), 301, 600);
        }
    }
}
