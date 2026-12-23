using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Orvano.Executor.Docker;
using Orvano.Executor.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>How a build is held to its disk cap (spec 0101, AC-5): what Docker is asked for, and when the watch measures.</summary>
public sealed class BuildDiskTests
{
    private const string Overlay = """{"DriverStatus":[["Backing Filesystem","xfs"],["Supports d_type","true"]]}""";
    private const string Containerd = """{"DriverStatus":[["driver-type","io.containerd.snapshotter.v1"]]}""";

    [Theory]
    [InlineData("auto", Overlay, true, "True,True")]
    [InlineData("auto", Overlay, false, "True,False,False")]
    [InlineData("auto", Containerd, true, "False,False")]
    [InlineData("off", Overlay, true, "False,False")]
    public async Task A_build_asks_docker_for_the_size_where_docker_holds_it(string mode, string info, bool taken, string expected)
    {
        var (quota, asked) = Quota(mode, info);

        await quota.CreateAsync(Create, TestContext.Current.CancellationToken);
        await quota.CreateAsync(Create, TestContext.Current.CancellationToken);

        Assert.Equal(expected, string.Join(',', asked));

        Task Create(bool held)
        {
            asked.Add(held);
            return held && !taken ? throw Refused() : Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(Overlay)]
    [InlineData(Containerd)]
    public async Task A_required_quota_that_docker_cannot_hold_refuses_the_build(string info)
    {
        var (quota, asked) = Quota("required", info);

        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<DiskQuotaUnavailableException>(() => quota.CreateAsync(held =>
            {
                asked.Add(held);
                return held ? throw Refused() : Task.CompletedTask;
            }, TestContext.Current.CancellationToken));
        }

        Assert.DoesNotContain(false, asked);
    }

    [Fact]
    public async Task Any_other_refusal_is_not_taken_for_a_missing_quota()
    {
        var (quota, asked) = Quota("auto", Overlay);

        await Assert.ThrowsAsync<DockerException>(() => quota.CreateAsync(held =>
        {
            asked.Add(held);
            throw new DockerException(HttpStatusCode.Conflict, "the name is already in use");
        }, TestContext.Current.CancellationToken));

        Assert.Equal([true], asked);
    }

    [Fact]
    public void The_watch_measures_at_its_interval_and_at_once_when_the_host_lost_more_than_the_build_has_left()
    {
        const long Mb = 1024 * 1024;
        var clock = new Clock();
        var watch = new DiskWatch(100 * Mb, TimeSpan.FromSeconds(2), 1000 * Mb, clock);

        clock.Advance(500);
        Assert.False(watch.IsDue(950 * Mb));
        Assert.True(watch.IsDue(899 * Mb));

        // 80 MB written: 20 are left, so a smaller fall is enough now, but never twice within a quarter of a second.
        watch.Measured(80 * Mb, 900 * Mb);
        clock.Advance(100);
        Assert.False(watch.IsDue(800 * Mb));
        clock.Advance(200);
        Assert.False(watch.IsDue(885 * Mb));
        Assert.True(watch.IsDue(879 * Mb));

        // A host whose free space cannot be read is measured at the interval alone.
        Assert.False(watch.IsDue(null));
        clock.Advance(1700);
        Assert.True(watch.IsDue(null));
    }

    private static DockerException Refused() => new(HttpStatusCode.InternalServerError,
        "--storage-opt is supported only for overlay over xfs with 'pquota' mount option");

    private static (BuildDiskQuota Quota, List<bool> Asked) Quota(string mode, string info)
    {
        var options = Settings.Options(s => s.Builds.DiskQuota = mode);
        var http = new HttpClient(new Info(info)) { BaseAddress = new Uri("http://docker-guard:2375") };
        return (new BuildDiskQuota(new DockerClient(http, options), options, NullLogger<BuildDiskQuota>.Instance), []);
    }

    private sealed class Info(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

        public void Advance(int milliseconds) => _now += TimeSpan.FromMilliseconds(milliseconds);

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
