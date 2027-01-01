using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Orvano.IntegrationTests;

/// <summary>
/// A server side socket a test scripts: it hands the connection the messages the test sends, records what the
/// connection sends, and after <see cref="Stall"/> never finishes a send, like a client that stopped reading.
/// </summary>
public sealed class ScriptedWebSocket : WebSocket
{
    private readonly Channel<byte[]> _inbound = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<string> _outbound = Channel.CreateUnbounded<string>();
    private readonly CancellationTokenSource _aborted = new();
    private readonly TaskCompletionSource _sendStuck = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebSocketState _state = WebSocketState.Open;
    private volatile bool _stalled;

    public override WebSocketCloseStatus? CloseStatus => null;

    public override string? CloseStatusDescription => null;

    public override WebSocketState State => _state;

    public override string? SubProtocol => "orvano.v1";

    /// <summary>Whether <see cref="Abort"/> ran.</summary>
    public bool Aborted => _aborted.IsCancellationRequested;

    /// <summary>From now on every send waits until the socket is aborted.</summary>
    public void Stall() => _stalled = true;

    /// <summary>
    /// Ends once a send waits after <see cref="Stall"/>. Until then the connection may drop a full queue before it sends
    /// any of it, and close without an abort.
    /// </summary>
    public Task SendStuck => _sendStuck.Task;

    public void Send(object message) => _inbound.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(message));

    /// <summary>The next message the connection sent, as JSON.</summary>
    public async Task<JsonElement> NextAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var document = JsonDocument.Parse(await _outbound.Reader.ReadAsync(timeout.Token));
        return document.RootElement.Clone();
    }

    public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        var result = await ReceiveAsync(buffer.AsMemory(), cancellationToken);
        return new WebSocketReceiveResult(result.Count, result.MessageType, result.EndOfMessage);
    }

    public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _aborted.Token);
        try
        {
            if (!await _inbound.Reader.WaitToReadAsync(linked.Token) || !_inbound.Reader.TryRead(out var message))
            {
                return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            }

            message.CopyTo(buffer);
            return new ValueWebSocketReceiveResult(message.Length, WebSocketMessageType.Text, true);
        }
        catch (OperationCanceledException) when (_aborted.IsCancellationRequested)
        {
            throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
        }
    }

    public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
    {
        if (_stalled)
        {
            _sendStuck.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, _aborted.Token);
            }
            catch (OperationCanceledException)
            {
                throw new WebSocketException(WebSocketError.ConnectionClosedPrematurely);
            }
        }

        _outbound.Writer.TryWrite(Encoding.UTF8.GetString(buffer));
    }

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
    {
        _state = WebSocketState.CloseSent;
        _inbound.Writer.TryComplete();
        return Task.CompletedTask;
    }

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
        CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

    public override void Abort()
    {
        _state = WebSocketState.Aborted;
        _aborted.Cancel();
    }

    public override void Dispose()
    {
        // The token source stays alive: the connection may still abort after the test lets go.
    }
}
