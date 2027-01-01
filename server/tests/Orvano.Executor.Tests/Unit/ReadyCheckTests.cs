using System.Net;
using System.Text;
using Orvano.Executor.Api;
using Orvano.Executor.Sandbox;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>
/// The readiness check (spec 0053, AC-6 and spec 0082, AC-10) takes a container's status and nothing more: these run it
/// through the handler the executor itself uses (<see cref="RunInvoker.Handler"/>), over connections that count what is read.
/// </summary>
public sealed class ReadyCheckTests
{
    private const string Chunked = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n";
    private const string Long = "HTTP/1.1 200 OK\r\nContent-Length: 1073741824\r\n\r\n";
    private const string NoLength = "HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n";
    private const string Plain = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(Chunked)]
    [InlineData(Long)]
    [InlineData(NoLength)]
    public async Task A_start_reads_only_the_head_of_the_readiness_answer_and_ends_the_connection(string head)
    {
        var app = new ScriptedApp(_ => head);
        using var sandbox = new FakeSandbox(app.Handler(), change: s => s.Sandbox.StartTimeout = TimeSpan.FromSeconds(2));
        var container = sandbox.Pool.Acquire(FakeSandbox.Project, FakeSandbox.Image, "k", 128, 1).Container;

        var ready = await sandbox.Runs.WaitReadyAsync(container, IPAddress.Loopback, Cancel);

        Assert.All(app.Connections, c => Assert.InRange(c.Taken, 1, 32 * 1024));
        Assert.True(ready);
        Assert.True(Assert.Single(app.Connections).Closed);
    }

    [Fact]
    public async Task The_probe_after_a_head_timeout_reads_only_the_head_and_keeps_an_instance_that_answers()
    {
        // The start gets a plain answer, so what is measured is the probe.
        var app = new ScriptedApp(n => n == 0 ? Plain : Chunked);
        using var sandbox = new FakeSandbox(app.Handler(), new FakeApp(async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("never reached");
        }), s => s.Sandbox.SiteProbeTimeout = TimeSpan.FromSeconds(1));

        var refused = await Assert.ThrowsAsync<SandboxProblemException>(() => sandbox.SiteAsync(Cancel, timeoutMs: 1000));

        Assert.Equal(SandboxErrors.Timeout, refused.Error);
        Assert.Equal(2, app.Connections.Count);
        Assert.InRange(app.Connections[1].Taken, 1, 32 * 1024);
        Assert.Equal((1, 0), sandbox.Pool.Counts());
        Assert.Single(sandbox.Docker.Running);
        Assert.True(app.Connections[1].Closed);
    }

    [Fact]
    public async Task A_head_without_end_is_cut_at_the_handlers_limit_and_is_not_ready()
    {
        var app = new ScriptedApp(_ => "HTTP/1.1 200 OK\r\nX-Long: ");
        using var sandbox = new FakeSandbox(app.Handler(), change: s => s.Sandbox.StartTimeout = TimeSpan.FromMilliseconds(500));
        var container = sandbox.Pool.Acquire(FakeSandbox.Project, FakeSandbox.Image, "k", 128, 1).Container;

        Assert.False(await sandbox.Runs.WaitReadyAsync(container, IPAddress.Loopback, Cancel));

        Assert.All(app.Connections, c => Assert.InRange(c.Taken, 1, 256 * 1024));
    }

    [Theory]
    [InlineData("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\n\r\n")]
    [InlineData("HTTP/1.1 204 No Content\r\n\r\n")]
    public async Task Only_200_is_ready(string head)
    {
        var app = new ScriptedApp(_ => head);
        using var sandbox = new FakeSandbox(app.Handler(), change: s => s.Sandbox.StartTimeout = TimeSpan.FromMilliseconds(300));
        var container = sandbox.Pool.Acquire(FakeSandbox.Project, FakeSandbox.Image, "k", 128, 1).Container;

        Assert.False(await sandbox.Runs.WaitReadyAsync(container, IPAddress.Loopback, Cancel));
    }

    /// <summary>A container that answers its n-th connection with a head, then chunks without end.</summary>
    private sealed class ScriptedApp(Func<int, string> head)
    {
        public List<ScriptedConnection> Connections { get; } = [];

        public SocketsHttpHandler Handler()
        {
            var handler = RunInvoker.Handler();
            handler.ConnectCallback = (_, _) =>
            {
                var connection = new ScriptedConnection(head(Connections.Count));
                Connections.Add(connection);
                return ValueTask.FromResult<Stream>(connection);
            };
            return handler;
        }
    }

    private sealed class ScriptedConnection(string head) : MemoryStream
    {
        // Far past what a head needs, and still small for a test; after it the answer waits for the connection's end.
        private const int Most = 8 * 1024 * 1024;
        private static readonly byte[] Chunk = Encoding.ASCII.GetBytes("1000\r\n" + new string('x', 4096) + "\r\n");
        private byte[] _next = Encoding.ASCII.GetBytes(head);
        private int _at;
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Taken { get; private set; }

        public bool Closed => _closed.Task.IsCompleted;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Taken >= Most)
            {
                // The client cancels a read by closing its connection.
                await _closed.Task.WaitAsync(cancellationToken);
                throw new IOException("closed");
            }

            if (_at == _next.Length)
            {
                (_next, _at) = (Chunk, 0);
            }

            var n = Math.Min(buffer.Length, _next.Length - _at);
            _next.AsMemory(_at, n).CopyTo(buffer);
            _at += n;
            Taken += n;
            return n;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        protected override void Dispose(bool disposing)
        {
            _closed.TrySetResult();
            base.Dispose(disposing);
        }
    }
}
