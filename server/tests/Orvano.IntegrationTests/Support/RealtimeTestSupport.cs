using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Events;
using Orvano.Modules.Realtime.Connections;
using Orvano.Modules.Realtime.Dispatch;

namespace Orvano.IntegrationTests;

/// <summary>
/// Spec 0042: sockets on a test host and the steps that move events to them. Test hosts run no pipeline, so a test
/// moves the outbox with <see cref="DeliverAsync"/>, which relays once and then runs the dispatcher until it is caught up.
/// </summary>
public static class RealtimeTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Starts the dispatcher at the log's head, as the hosted loop does on startup. Call once per host first.</summary>
    internal static async Task StartRealtimeAsync(this OrvanoAppFactory host)
    {
        await host.Services.GetRequiredService<OutboxRelayService>().RelayOnceAsync(Cancel);
        await host.Dispatcher().DispatchOnceAsync(Cancel);
    }

    internal static RealtimeDispatcher Dispatcher(this OrvanoAppFactory host) => host.Services.GetRequiredService<RealtimeDispatcher>();

    internal static ConnectionRegistry Connections(this OrvanoAppFactory host) => host.Services.GetRequiredService<ConnectionRegistry>();

    /// <summary>Waits until the server holds <paramref name="count"/> connections: a closed one leaves after its close frame.</summary>
    internal static async Task WaitForConnectionsAsync(this OrvanoAppFactory host, int count)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (host.Connections().Count != count)
        {
            Assert.True(DateTime.UtcNow < until, $"Expected {count} connections, still {host.Connections().Count}.");
            await Task.Delay(20, Cancel);
        }
    }

    /// <summary>Moves the outbox into the log and hands every new event to the sockets.</summary>
    internal static async Task DeliverAsync(this OrvanoAppFactory host)
    {
        await host.Services.GetRequiredService<OutboxRelayService>().RelayOnceAsync(Cancel);
        while (await host.Dispatcher().DispatchOnceAsync(Cancel))
        {
        }
    }

    /// <summary>Opens a socket on <c>/v1/realtime</c> offering <c>orvano.v1</c>.</summary>
    internal static async Task<RealtimeClient> ConnectAsync(this OrvanoAppFactory host, string project, string? protocol = "orvano.v1")
    {
        var client = host.Server.CreateWebSocketClient();
        if (protocol is not null)
        {
            client.SubProtocols.Add(protocol);
        }

        var socket = await client.ConnectAsync(new Uri(host.Server.BaseAddress, $"v1/realtime?project={project}").ToWebSocket(), Cancel);
        return new RealtimeClient(socket);
    }

    /// <summary>Opens a socket and signs in with <paramref name="token"/> (none: a guest), answering the <c>ready</c> message.</summary>
    internal static async Task<(RealtimeClient Client, JsonElement Ready)> SignedInAsync(this OrvanoAppFactory host, string project, string? token)
    {
        var client = await host.ConnectAsync(project);
        await client.SendAsync(token is null ? new { type = "auth" } : new { type = "auth", token });
        var ready = await client.ExpectAsync("ready");
        return (client, ready);
    }

    /// <summary>Subscribes and waits for <c>subscribed</c>.</summary>
    internal static async Task SubscribeAsync(this RealtimeClient client, string id, string channel, object? filter = null)
    {
        await client.SendAsync(filter is null ? new { type = "subscribe", id, channel } : new { type = "subscribe", id, channel, filter });
        var subscribed = await client.ExpectAsync("subscribed");
        Assert.Equal(id, subscribed.GetProperty("id").GetString());
    }

    private static Uri ToWebSocket(this Uri uri) => new UriBuilder(uri) { Scheme = uri.Scheme == "https" ? "wss" : "ws" }.Uri;
}

/// <summary>One test socket: sends JSON, reads messages one at a time, and reports the close.</summary>
internal sealed class RealtimeClient(WebSocket socket) : IAsyncDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private Task<JsonElement?>? _pending;

    public WebSocket Socket { get; } = socket;

    public string? SubProtocol => Socket.SubProtocol;

    public Task SendAsync(object message) =>
        SendTextAsync(JsonSerializer.Serialize(message));

    public Task SendTextAsync(string text) =>
        Socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, TestContext.Current.CancellationToken);

    /// <summary>The next message, or null when the socket closed.</summary>
    public async Task<JsonElement?> ReceiveAsync(TimeSpan? timeout = null)
    {
        _pending ??= ReadAsync();
        var done = await Task.WhenAny(_pending, Task.Delay(timeout ?? Wait, TestContext.Current.CancellationToken));
        if (done != _pending)
        {
            throw new TimeoutException("No realtime message arrived.");
        }

        var message = await _pending;
        _pending = null;
        return message;
    }

    /// <summary>The next message, which must have the given <c>type</c>.</summary>
    public async Task<JsonElement> ExpectAsync(string type)
    {
        var message = await ReceiveAsync() ?? throw new InvalidOperationException($"The socket closed ({Socket.CloseStatus} {Socket.CloseStatusDescription}) before {type}.");
        Assert.True(message.GetProperty("type").GetString() == type, $"Expected {type}, got {message.GetRawText()}");
        return message;
    }

    /// <summary>The next <c>error</c>, which must carry <paramref name="code"/>.</summary>
    public async Task<JsonElement> ExpectErrorAsync(string code)
    {
        var error = await ExpectAsync("error");
        Assert.Equal(code, error.GetProperty("code").GetString());
        return error;
    }

    /// <summary>The next <c>event</c>: its subscription IDs and its <c>event</c> object.</summary>
    public async Task<(string[] Subscriptions, JsonElement Event)> ExpectEventAsync()
    {
        var message = await ExpectAsync("event");
        return ([.. message.GetProperty("subscriptions").EnumerateArray().Select(s => s.GetString()!)], message.GetProperty("event"));
    }

    /// <summary>Proves nothing is waiting: sends a ping and requires the next message to be its pong.</summary>
    public async Task ExpectNothingAsync()
    {
        await SendAsync(new { type = "ping" });
        var next = await ReceiveAsync();
        Assert.True(next is { } m && m.GetProperty("type").GetString() == "pong", $"Expected nothing before the pong, got {next?.GetRawText() ?? "a close"}");
    }

    /// <summary>Waits for the close and answers its code.</summary>
    public async Task<int> ExpectCloseAsync()
    {
        var message = await ReceiveAsync();
        Assert.True(message is null, $"Expected a close, got {message?.GetRawText()}");
        return (int)Socket.CloseStatus!.Value;
    }

    private async Task<JsonElement?> ReadAsync()
    {
        var buffer = new byte[1 << 20];
        var count = 0;
        while (true)
        {
            var result = await Socket.ReceiveAsync(buffer.AsMemory(count), CancellationToken.None);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (Socket.State == WebSocketState.CloseReceived)
                {
                    try
                    {
                        await Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                    }
                    catch (Exception exception) when (exception is IOException or ObjectDisposedException or WebSocketException)
                    {
                        // The server already let go of its side; the close it sent is what the test reads.
                    }
                }

                return null;
            }

            count += result.Count;
            if (result.EndOfMessage)
            {
                using var document = JsonDocument.Parse(buffer.AsMemory(0, count));
                return document.RootElement.Clone();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        // A read may be pending, so no close handshake: cut the socket.
        Socket.Abort();
        Socket.Dispose();
        return ValueTask.CompletedTask;
    }
}
