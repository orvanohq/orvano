using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Orvano.Executor.Egress;
using Orvano.Executor.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>An answer passes the egress proxy when it comes, also while the request's body is still sent (spec 0053, AC-7).</summary>
public sealed class EarlyAnswerTests
{
    private const string Project = FakeSandbox.Project;
    private const string Refused = "HTTP/1.1 413 Content Too Large\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_client_that_waits_for_100_continue_gets_it_and_then_its_answer()
    {
        await using var proxy = await Proxy.StartAsync(async server =>
        {
            Assert.Contains("Expect: 100-continue", await ReadHeadAsync(server), StringComparison.Ordinal);
            await WriteAsync(server, "HTTP/1.1 100 Continue\r\n\r\n");
            var body = new byte[5];
            await server.ReadExactlyAsync(body, Cancel);
            await WriteAsync(server, $"HTTP/1.1 200 OK\r\nContent-Length: 5\r\nConnection: close\r\n\r\n{Encoding.ASCII.GetString(body)}");
        });
        await using var client = await proxy.ConnectAsync();

        await WriteAsync(client, Head(5, "Expect: 100-continue\r\n"));
        Assert.StartsWith("HTTP/1.1 100 Continue", await ReadHeadAsync(client), StringComparison.Ordinal);
        await WriteAsync(client, "hello");

        Assert.EndsWith("\r\n\r\nhello", await ReadAllAsync(client), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answer_before_the_end_of_the_body_reaches_the_client_at_once()
    {
        await using var proxy = await Proxy.StartAsync(async server =>
        {
            await ReadHeadAsync(server);
            await WriteAsync(server, Refused);
        });
        await using var client = await proxy.ConnectAsync();

        await WriteAsync(client, Head(1_000_000) + "only the first bytes");

        Assert.StartsWith("HTTP/1.1 413", await ReadAllAsync(client), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_client_that_reads_only_after_its_whole_body_still_gets_an_early_answer()
    {
        await using var proxy = await Proxy.StartAsync(async server =>
        {
            await ReadHeadAsync(server);
            await WriteAsync(server, Refused);
        });
        await using var client = await proxy.ConnectAsync();

        await WriteAsync(client, Head(20_000_000));
        var chunk = new byte[1_000_000];
        for (var i = 0; i < 20; i++)
        {
            await client.WriteAsync(chunk, Cancel);
        }

        Assert.StartsWith("HTTP/1.1 413", await ReadAllAsync(client), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_upstream_that_resets_after_its_answer_ends_no_body_the_client_still_sends()
    {
        var passed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var proxy = await Proxy.StartAsync(async server =>
        {
            await ReadHeadAsync(server);
            await WriteAsync(server, Refused);
            await passed.Task.WaitAsync(Cancel);

            // What closing with the body unread does on Linux, on every system.
            server.Socket.Close(0);
            reset.SetResult();
        });
        await using var client = await proxy.ConnectAsync();

        await WriteAsync(client, Head(20_000_000));
        Assert.StartsWith("HTTP/1.1 413", await ReadHeadAsync(client), StringComparison.Ordinal);
        passed.SetResult();
        await reset.Task.WaitAsync(Cancel);

        // The end of the answer comes at once, and the rest of the body is still taken.
        Assert.Equal("", await ReadAllAsync(client));
        var chunk = new byte[1_000_000];
        for (var i = 0; i < 20; i++)
        {
            await client.WriteAsync(chunk, Cancel);
        }
    }

    [Fact]
    public async Task A_client_that_leaves_in_its_body_ends_the_request_upstream()
    {
        var left = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var proxy = await Proxy.StartAsync(async server =>
        {
            await ReadHeadAsync(server);
            var buffer = new byte[100];
            int read;
            while ((read = await server.ReadAsync(buffer, Cancel)) > 0)
            {
            }

            left.TrySetResult(read);
        });
        await using (var client = await proxy.ConnectAsync())
        {
            await WriteAsync(client, Head(1000) + "hello");
        }

        Assert.Equal(0, await left.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel));
    }

    private static string Head(int length, string more = "") =>
        $"POST http://orvano.internal/v1/files HTTP/1.1\r\nHost: orvano.internal\r\nContent-Length: {length}\r\n{more}\r\n";

    internal static async Task WriteAsync(NetworkStream stream, string text) => await stream.WriteAsync(Encoding.ASCII.GetBytes(text), Cancel);

    internal static async Task<string> ReadHeadAsync(NetworkStream stream)
    {
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            await stream.ReadExactlyAsync(one, Cancel).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Cancel);
            head.Append((char)one[0]);
        }

        return head.ToString();
    }

    internal static async Task<string> ReadAllAsync(NetworkStream stream)
    {
        using var all = new MemoryStream();
        await stream.CopyToAsync(all, Cancel).WaitAsync(TimeSpan.FromSeconds(5), Cancel);
        return Encoding.ASCII.GetString(all.ToArray());
    }

    /// <summary>The proxy on a loopback address that plays a project network, its API route leading to a server the test plays.</summary>
    internal sealed class Proxy : IAsyncDisposable
    {
        private readonly Meters _meters = new();
        private readonly TcpListener _server = new(IPAddress.Loopback, 0);
        private readonly EgressProxy _proxy;
        private readonly int _port;

        private Proxy(Action<ExecutorSettings>? more, TimeSpan? linger)
        {
            _server.Start();
            using (var free = new TcpListener(IPAddress.Loopback, 0))
            {
                free.Start();
                _port = ((IPEndPoint)free.LocalEndpoint).Port;
            }

            var options = Settings.Options(s =>
            {
                s.Sandbox.SubnetPool = "127.0.0.0/8";
                s.Egress.Port = _port;
                s.Egress.ApiUpstream = $"http://127.0.0.1:{((IPEndPoint)_server.LocalEndpoint).Port}";
                more?.Invoke(s);
            });
            var addresses = new AddressMap();
            addresses.AddNetwork(IPAddress.Loopback, Project);
            addresses.Register(new AddressLease(Project, IPAddress.Loopback, SandboxKind.Run, "client"));
            var metrics = new ExecutorMetrics(_meters, new RunPool(options, new Naming(options), TimeProvider.System));
            _proxy = new EgressProxy(addresses, options, metrics, NullLogger<EgressProxy>.Instance);
            _proxy.LingerLimit = linger ?? _proxy.LingerLimit;
        }

        public static async Task<Proxy> StartAsync(
            Func<NetworkStream, Task> serve, Action<ExecutorSettings>? more = null, TimeSpan? linger = null)
        {
            var proxy = new Proxy(more, linger);
            await proxy._proxy.StartAsync(Cancel);
            _ = Task.Run(async () =>
            {
                using var socket = await proxy._server.AcceptSocketAsync(Cancel);
                await using var stream = new NetworkStream(socket);
                await serve(stream);
            }, Cancel);
            return proxy;
        }

        public async Task<NetworkStream> ConnectAsync()
        {
            for (var attempt = 0; ; attempt++)
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, _port), Cancel);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (SocketException) when (attempt < 50)
                {
                    socket.Dispose();
                    await Task.Delay(50, Cancel);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _proxy.StopAsync(CancellationToken.None);
            _proxy.Dispose();
            _server.Dispose();
            _meters.Dispose();
        }
    }

    private sealed class Meters : IMeterFactory
    {
        public Meter Create(MeterOptions options) => new(options);

        public void Dispose()
        {
        }
    }
}
