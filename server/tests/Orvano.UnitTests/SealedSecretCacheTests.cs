using Orvano.Modules.Functions.Secrets;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The sealed secrets kept for site instances (spec 0082, AC-11).</summary>
public sealed class SealedSecretCacheTests
{
    [Fact]
    public void A_read_that_began_before_a_change_is_never_kept()
    {
        var cache = new SealedSecretCache(TimeProvider.System);
        var project = ProjectId.New();
        var before = cache.Drops;
        cache.Drop(project);

        cache.Keep(project, [("KEY", [1])], before);
        Assert.Null(cache.Find(project));

        cache.Keep(project, [("KEY", [2])], cache.Drops);
        Assert.Equal([2], Assert.Single(cache.Find(project)!).Sealed);
        cache.Drop(project);
        Assert.Null(cache.Find(project));
    }
}
