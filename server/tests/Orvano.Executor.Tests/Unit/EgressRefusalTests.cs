using System.Net;
using System.Net.Sockets;
using static Orvano.Executor.Tests.Unit.EarlyAnswerTests;

namespace Orvano.Executor.Tests.Unit;

/// <summary>The egress proxy's own refusals reach a client that is still sending, and hold no more connections for it (spec 0053, AC-7).</summary>
public sealed class EgressRefusalTests
{
    private const string Body = "Content-Length: 20000000\r\n\r\n";
    private const string Endless = "CONNECT denied.example:443 HTTP/1.1\r\n\r\n";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("", "POST http://denied.example/ HTTP/1.1\r\n" + Body, "403", "host_not_allowed")]
    [InlineData("", "POST http://allowed.example:81/ HTTP/1.1\r\n" + Body, "403", "port_not_allowed")]
    [InlineData("", "POST http://127.0.0.1/ HTTP/1.1\r\n" + Body, "403", "address_not_allowed")]
    [InlineData("", "POST http://orvano.internal/admin HTTP/1.1\r\n" + Body, "403", "path_not_allowed")]
    [InlineData("", "POST http://orvano.internal/v1/files HTTP/1.1\r\n" + Body, "502", "the destination did not answer")]
    [InlineData("", "POST http://denied.example/ HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n", "400", "bad request")]
    [InlineData("", Endless, "403", "host_not_allowed")]
    [InlineData("CONNECT orvano.internal:80 HTTP/1.1\r\n\r\n", "POST /admin HTTP/1.1\r\nHost: orvano.internal\r\n" + Body, "403", "path_not_allowed")]
    public async Task A_refusal_reaches_a_client_that_still_sends_a_large_body(string tunnel, string head, string status, string says)
    {
        await using var proxy = await StartAsync();
        await using var client = await proxy.ConnectAsync();
        if (tunnel.Length > 0)
        {
            await WriteAsync(client, tunnel);
            Assert.StartsWith("HTTP/1.1 200", await ReadHeadAsync(client), StringComparison.Ordinal);
        }

        await WriteAsync(client, head);
        var chunk = new byte[1_000_000];
        for (var i = 0; i < 20; i++)
        {
            await client.WriteAsync(chunk, Cancel);
        }

        var answer = await ReadAllAsync(client);
        Assert.StartsWith($"HTTP/1.1 {status}", answer, StringComparison.Ordinal);
        Assert.Contains(says, answer, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_client_that_still_sends_counts_against_its_projects_share()
    {
        await using var proxy = await StartAsync(more: s => s.Egress.MaxTunnelsPerProject = 1);
        await using (var refused = await proxy.ConnectAsync())
        {
            await WriteAsync(refused, Endless);
            Assert.Contains("403", await ReadAllAsync(refused), StringComparison.Ordinal);

            // One past the share is told so and let go at once: it never waits for what its client may still send.
            await using var busy = await proxy.ConnectAsync();
            Assert.StartsWith("HTTP/1.1 503", await ReadAllAsync(busy), StringComparison.Ordinal);
            await ClosedAsync(busy, TimeSpan.FromSeconds(2));
        }

        for (var attempt = 0; ; attempt++)
        {
            await using var next = await proxy.ConnectAsync();
            await WriteAsync(next, "GET http://denied.example/ HTTP/1.1\r\n\r\n");
            var answer = await ReadAllAsync(next);
            if (attempt == 50 || answer.StartsWith("HTTP/1.1 403", StringComparison.Ordinal))
            {
                Assert.StartsWith("HTTP/1.1 403", answer, StringComparison.Ordinal);
                break;
            }

            await Task.Delay(50, Cancel);
        }
    }

    [Theory]
    [InlineData("GET http://denied.example/ HTTP/1.1\r\n\r\n")]
    [InlineData("POST http://denied.example/ HTTP/1.1\r\nContent-Length: 5\r\n\r\nhello")]
    public async Task A_refused_request_that_is_all_there_ends_at_once(string request)
    {
        await using var proxy = await StartAsync();
        await using var client = await proxy.ConnectAsync();

        await WriteAsync(client, request);

        Assert.StartsWith("HTTP/1.1 403", await ReadAllAsync(client), StringComparison.Ordinal);
        await ClosedAsync(client, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task A_refused_client_that_never_stops_sending_is_cut_off_at_the_limit()
    {
        await using var proxy = await StartAsync(linger: TimeSpan.FromMilliseconds(500));
        await using var client = await proxy.ConnectAsync();

        await WriteAsync(client, Endless);

        Assert.StartsWith("HTTP/1.1 403", await ReadAllAsync(client), StringComparison.Ordinal);
        await ClosedAsync(client, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_refused_client_that_sends_nothing_more_is_cut_off_when_idle()
    {
        await using var proxy = await StartAsync(more: s => s.Egress.IdleTimeout = TimeSpan.FromSeconds(1));
        await using var client = await proxy.ConnectAsync();

        await WriteAsync(client, Endless);
        Assert.StartsWith("HTTP/1.1 403", await ReadAllAsync(client), StringComparison.Ordinal);

        // Nothing is sent, so only the idle limit ends it before the 10 seconds; the first byte after that finds it closed.
        await Task.Delay(TimeSpan.FromSeconds(4), Cancel);
        await ClosedAsync(client, TimeSpan.FromSeconds(1));
    }

    private static Task<Proxy> StartAsync(Action<ExecutorSettings>? more = null, TimeSpan? linger = null) =>
        Proxy.StartAsync(_ => Task.CompletedTask, s =>
        {
            s.Egress.RunHosts = "allowed.example,127.0.0.1";

            // Nothing listens there: what the API route answers when orvano is down.
            s.Egress.ApiUpstream = $"http://127.0.0.1:{FreePort()}";
            more?.Invoke(s);
        }, linger);

    private static int FreePort()
    {
        using var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        return ((IPEndPoint)free.LocalEndpoint).Port;
    }

    /// <summary>Sends a byte now and then until the other side turns out to be closed, and not only done answering.</summary>
    private static async Task ClosedAsync(NetworkStream client, TimeSpan within)
    {
        var until = DateTimeOffset.UtcNow + within;
        await Assert.ThrowsAsync<IOException>(async () =>
        {
            while (DateTimeOffset.UtcNow < until)
            {
                await client.WriteAsync(new byte[1], Cancel);
                await Task.Delay(50, Cancel);
            }
        });
    }
}
