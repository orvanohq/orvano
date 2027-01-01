namespace Orvano.Executor.Tests.Unit;

/// <summary>A site request ends at its <c>max_duration_ms</c>, whoever is slow (spec 0082, AC-9).</summary>
public sealed class SiteAnswerTimeTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_caller_that_stops_reading_holds_the_instance_no_longer_than_the_request_may_last()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());

        await sandbox.SiteAsync(Cancel, timeoutMs: 1000, maxDurationMs: 1000, output: new StoppedReader()).WaitAsync(TimeSpan.FromSeconds(10), Cancel);

        Assert.Equal((1, 0), sandbox.Pool.Counts());
    }

    /// <summary>A caller that takes nothing.</summary>
    private sealed class StoppedReader : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            await Task.Delay(Timeout.Infinite, cancellationToken);
    }
}
