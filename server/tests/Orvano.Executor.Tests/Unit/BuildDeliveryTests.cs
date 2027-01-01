using System.Buffers.Binary;
using System.Text;

namespace Orvano.Executor.Tests.Unit;

/// <summary>A build's result and its end never depend on how fast its log is read or on one Docker call (spec 0053, AC-5).</summary>
public sealed class BuildDeliveryTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_build_that_ended_in_time_keeps_its_result_when_its_log_is_read_slowly()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());
        sandbox.Docker.Log = LogLine("hello");
        sandbox.Docker.Intercept = EndBuild(sandbox);
        var output = new SlowReader(async ct => await Task.Delay(TimeSpan.FromSeconds(1.5), ct));

        await sandbox.BuildAsync(output, Cancel, timeoutMs: 1000);

        Assert.Contains("\"succeeded\"", output.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_caller_that_stops_reading_gives_the_build_slot_back()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());
        sandbox.Builds.LogDeliveryLimit = TimeSpan.FromMilliseconds(100);
        sandbox.Docker.Log = LogLine("hello");
        sandbox.Docker.Intercept = EndBuild(sandbox);

        await sandbox.BuildAsync(new SlowReader(ct => Task.Delay(Timeout.Infinite, ct)), Cancel).WaitAsync(TimeSpan.FromSeconds(10), Cancel);

        Assert.Equal(0, sandbox.Builds.Running);
        Assert.Empty(sandbox.Docker.Running);
        Assert.Empty(sandbox.Docker.Images);
    }

    [Fact]
    public async Task A_kill_that_failed_is_sent_again()
    {
        using var sandbox = new FakeSandbox(FakeApp.Hello());
        var kills = 0;
        sandbox.Docker.Intercept = (request, _) => Task.FromResult(
            request.EndsWith("/kill", StringComparison.Ordinal) && Interlocked.Increment(ref kills) == 1 ? FakeSandbox.DockerNames.Failed() : null);
        var output = new MemoryStream();

        await sandbox.BuildAsync(output, Cancel, timeoutMs: 1000).WaitAsync(TimeSpan.FromSeconds(15), Cancel);

        Assert.Contains("\"timeout\"", Encoding.UTF8.GetString(output.ToArray()), StringComparison.Ordinal);
        Assert.Empty(sandbox.Docker.Running);
    }

    /// <summary>Lets the build's command end well as soon as the executor waits for it.</summary>
    private static Func<string, CancellationToken, Task<HttpResponseMessage?>> EndBuild(FakeSandbox sandbox) => (request, _) =>
    {
        if (request.EndsWith("/wait", StringComparison.Ordinal))
        {
            sandbox.Docker.Exit(request.Split('/')[2], 0);
        }

        return Task.FromResult<HttpResponseMessage?>(null);
    };

    private static byte[] LogLine(string text)
    {
        var payload = Encoding.UTF8.GetBytes(text + "\n");
        var frame = new byte[8 + payload.Length];
        frame[0] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4), (uint)payload.Length);
        payload.CopyTo(frame, 8);
        return frame;
    }

    /// <summary>A caller that takes each log line only after <paramref name="wait"/>.</summary>
    private sealed class SlowReader(Func<CancellationToken, Task> wait) : MemoryStream
    {
        public string Text => Encoding.UTF8.GetString(ToArray());

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Encoding.UTF8.GetString(buffer.Span).Contains("\"log\"", StringComparison.Ordinal))
            {
                await wait(cancellationToken);
            }

            await base.WriteAsync(buffer, cancellationToken);
        }
    }
}
