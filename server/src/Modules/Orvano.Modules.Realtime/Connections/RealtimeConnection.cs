using System.Buffers;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Events;
using Orvano.Modules.Realtime.Protocol;
using Orvano.Modules.Realtime.Resume;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Realtime;

namespace Orvano.Modules.Realtime.Connections;

/// <summary>The states of a connection (spec 0042, "Data model").</summary>
internal enum ConnectionState
{
    AwaitingAuth,
    Checking,
    Ready,
    Closing,
}

/// <summary>One connection as the stats count sees it (spec 0050).</summary>
/// <param name="Ready">Signed in, with no close pending.</param>
/// <param name="CallerKind">The caller kind (<c>user</c>, <c>guest</c>, <c>api_key</c>, <c>agent</c>) when ready.</param>
/// <param name="Subscriptions">Its subscriptions when ready.</param>
internal readonly record struct ConnectionSnapshot(bool Ready, string? CallerKind, int Subscriptions);

/// <summary>
/// One WebSocket (spec 0042, "Connection lifecycle"): a reader loop that handles the client's messages one at a time,
/// a writer loop that drains the send queue, the caller with its timers, the subscriptions, and the buffer of control
/// events kept while a credential check is in flight. Everything the dispatcher touches is guarded by
/// <see cref="Gate"/>; the dispatcher never waits for the socket.
/// </summary>
internal sealed partial class RealtimeConnection : IDisposable
{
    private const int MaxBuffered = 1_000;
    private const string PendingKind = "pending";
    private static readonly TimeSpan CloseGrace = TimeSpan.FromSeconds(5);

    // A timer takes at most about 49 days; a credential may live for years. A later expiry is armed again on the way.
    private static readonly TimeSpan MaxExpiryWait = TimeSpan.FromDays(30);

    private WebSocket _socket = null!;
    private readonly ConnectionServices _services;
    private readonly Channel<byte[]> _outbox = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<string, Subscription> _subscriptions = new(StringComparer.Ordinal);
    private readonly List<RecordedEvent> _buffer = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _ended;
    private readonly Queue<long> _window = new();

    private ConnectionState _state = ConnectionState.AwaitingAuth;
    private ConnectionCaller? _caller;
    private long _joinPosition;
    private bool _checkInFlight;
    private ProjectEntry? _entry;
    private bool _signedIn;
    private string? _credentialKey;
    private string _countedAs = PendingKind;
    private int _queuedMessages;
    private long _queuedBytes;
    private (int Code, string Reason)? _close;
    private bool _discard;
    private ITimer? _authTimer;
    private ITimer? _expiryTimer;
    private byte[] _binding = [];
    private long _cursorFloor = -1;

    // After a complete resume, R (spec 0046, AC-4): the replay covered every event up to it, so a live one at or below
    // it is dropped. Kept apart from the join position, below which control events are ignored.
    private long _replayedTo = -1;

    public RealtimeConnection(ProjectSummary project, IPAddress? clientIp, ConnectionServices services)
    {
        ArgumentNullException.ThrowIfNull(project);
        _services = services;
        ProjectId = project.Id;
        OrganizationId = project.OrganizationId;
        ClientIp = clientIp;
        _ended = _lifetime.Token;
    }

    /// <summary>A random ID for logs only.</summary>
    public Guid Id { get; } = Guid.NewGuid();

    public ProjectId ProjectId { get; }

    public OrganizationId OrganizationId { get; }

    public IPAddress? ClientIp { get; }

    /// <summary>Guards the caller, the state, the subscriptions, the buffer and the send queue.</summary>
    public object Gate { get; } = new();

    /// <summary>The caller once signed in.</summary>
    public ConnectionCaller? Caller
    {
        get
        {
            lock (Gate)
            {
                return _caller;
            }
        }
    }

    private RealtimeOptions Options => _services.Options;

    private bool IsClosing
    {
        get
        {
            lock (Gate)
            {
                return _close is not null;
            }
        }
    }

    /// <summary>Gives the connection its accepted socket, once, before <see cref="RunAsync"/>.</summary>
    public void Attach(WebSocket socket) => _socket = socket;

    /// <summary>Runs the connection until it closes. Never throws.</summary>
    public async Task RunAsync(CancellationToken stopping)
    {
        _services.Metrics.Connected(PendingKind);
        var stoppingRegistration = stopping.Register(() => Close(RealtimeCloseCodes.Stopping, "server stopping", null));
        _authTimer = _services.Time.CreateTimer(_ => OnAuthTimeout(), null, Options.AuthTimeout, Timeout.InfiniteTimeSpan);
        var writer = Task.Run(WriteLoopAsync, CancellationToken.None);
        var reader = Task.Run(ReadLoopAsync, CancellationToken.None);
        try
        {
            await writer.ConfigureAwait(false);
            if (await Task.WhenAny(reader, Task.Delay(CloseGrace, CancellationToken.None)).ConfigureAwait(false) != reader)
            {
                _socket.Abort();
            }

            await reader.ConfigureAwait(false);
        }
        finally
        {
            await stoppingRegistration.DisposeAsync().ConfigureAwait(false);
            await _lifetime.CancelAsync().ConfigureAwait(false);
            Dispose();
            LeaveRooms();
            _services.Registry.Leave(this, _entry, _signedIn, _credentialKey);
            int subscriptions;
            string kind;
            lock (Gate)
            {
                subscriptions = _subscriptions.Count;
                foreach (var subscription in _subscriptions.Values)
                {
                    _services.Metrics.Unsubscribed(subscription.Name.MetricName);
                }

                _subscriptions.Clear();
                kind = _countedAs;
            }

            _services.Metrics.Disconnected(kind);
            LogClosed(_services.Logger, Id, ProjectId, kind, _close?.Code ?? 1006, subscriptions);
        }
    }

    // ---------------------------------------------------------------- closing and the send queue

    /// <summary>
    /// Closes the connection once: sends <paramref name="error"/> (unless <paramref name="discard"/>), then the close
    /// frame. Nothing queued after this is sent. Safe from any thread, under the gate or not.
    /// </summary>
    public void Close(int code, string reason, byte[]? error, bool discard = false)
    {
        lock (Gate)
        {
            if (_close is not null)
            {
                return;
            }

            _close = (code, Truncate(reason));
            _state = ConnectionState.Closing;
            _discard = discard;
            if (error is not null && !discard)
            {
                _outbox.Writer.TryWrite(error);
            }

            _outbox.Writer.TryComplete();
        }

        _services.Metrics.Closed(code);
        ScheduleRoomCleanup();

        // A client that never reads can hold a send forever: give it the grace, then cut the socket, unless the
        // connection ended by itself before.
        _ = Task.Delay(CloseGrace * 2, _ended).ContinueWith(_ => _socket.Abort(), CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    /// <summary>Closes with an error message for <paramref name="definition"/> and its close code.</summary>
    public void End(ErrorDefinition definition, int code, string message, string? hint = null) =>
        Close(code, definition.Code, ServerFrames.Error(definition, message, hint));

    /// <summary>Queues a frame under the caps (AC-16); a full queue closes the connection with 4008. Call under the gate or not.</summary>
    public bool TryEnqueue(byte[] frame)
    {
        lock (Gate)
        {
            if (_close is not null)
            {
                return false;
            }

            if (_queuedMessages + 1 > Options.SendQueueMessages || _queuedBytes + frame.Length > Options.SendQueueBytes)
            {
                Close(RealtimeCloseCodes.TooSlow, RealtimeErrors.TooSlow.Code, null, discard: true);
                return false;
            }

            _queuedMessages++;
            _queuedBytes += frame.Length;
            return _outbox.Writer.TryWrite(frame);
        }
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var frame in _outbox.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
            {
                bool discard;
                lock (Gate)
                {
                    _queuedMessages--;
                    _queuedBytes -= frame.Length;
                    discard = _discard;
                }

                if (!discard)
                {
                    await _socket.SendAsync(frame, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None).ConfigureAwait(false);
                }
            }

            (int Code, string Reason) close;
            lock (Gate)
            {
                close = _close ?? (1000, string.Empty);
            }

            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var timeout = new CancellationTokenSource(CloseGrace);
                await _socket.CloseOutputAsync((WebSocketCloseStatus)close.Code, close.Reason, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
        {
            // The peer went away; the reader ends on its own.
            Close(1006, "aborted", null, discard: true);
        }
    }

    // ---------------------------------------------------------------- reading

    private async Task ReadLoopAsync()
    {
        // One byte past the limit, so a message of exactly the limit is told from a longer one.
        var size = Options.MaxMessageBytes + 1;
        var buffer = ArrayPool<byte>.Shared.Rent(size);
        try
        {
            while (true)
            {
                var count = 0;
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(buffer.AsMemory(count, size - count), CancellationToken.None).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        Close(1000, string.Empty, null);
                        return;
                    }

                    count += result.Count;
                    if (count == size)
                    {
                        Close(RealtimeCloseCodes.TooBig, "message too big", null);
                        return;
                    }
                }
                while (!result.EndOfMessage);

                if (IsClosing)
                {
                    continue;
                }

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    Close(RealtimeCloseCodes.BinaryFrame, "binary frames are not accepted", null);
                    continue;
                }

                if (!CountMessage())
                {
                    End(RealtimeErrors.RateLimited, RealtimeCloseCodes.Limited,
                        $"More than {Options.MaxMessagesPerWindow} messages in {RealtimeProtocol.WindowSeconds} seconds.");
                    continue;
                }

                await HandleAsync(buffer.AsMemory(0, count)).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException or IOException)
        {
            Close(1006, "aborted", null, discard: true);
        }
        catch (Exception exception)
        {
            LogFailed(_services.Logger, exception, Id);
            Close(1011, "internal error", null, discard: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private bool CountMessage()
    {
        var now = _services.Time.GetTimestamp();
        var window = TimeSpan.FromSeconds(RealtimeProtocol.WindowSeconds);
        while (_window.Count > 0 && _services.Time.GetElapsedTime(_window.Peek(), now) >= window)
        {
            _window.Dequeue();
        }

        if (_window.Count >= Options.MaxMessagesPerWindow)
        {
            return false;
        }

        _window.Enqueue(now);
        return true;
    }

    private async Task HandleAsync(ReadOnlyMemory<byte> frame)
    {
        ConnectionState state;
        lock (Gate)
        {
            state = _state;
        }

        using var message = ClientMessage.TryParse(frame, out var problem);
        if (state == ConnectionState.AwaitingAuth)
        {
            if (message?.Type != "auth")
            {
                End(RealtimeErrors.AuthRequired, RealtimeCloseCodes.Credential, "The first message must be auth.");
                return;
            }

            await AuthAsync(message).ConfigureAwait(false);
            return;
        }

        if (message is null)
        {
            TryEnqueue(ServerFrames.Error(RealtimeErrors.MessageInvalid, problem ?? "The message is not understood."));
            return;
        }

        switch (message.Type)
        {
            case "auth":
                await RenewAsync(message).ConfigureAwait(false);
                break;
            case "subscribe":
                await SubscribeAsync(message).ConfigureAwait(false);
                break;
            case "unsubscribe":
                Unsubscribe(message);
                break;
            case "ping":
                lock (Gate)
                {
                    TryEnqueue(ServerFrames.Pong(CursorAt(Place())));
                }

                break;
            case "resume":
                await ResumeAsync(message).ConfigureAwait(false);
                break;
            case "presence":
                await PresenceAsync(message).ConfigureAwait(false);
                break;
            case "broadcast":
                await BroadcastAsync(message).ConfigureAwait(false);
                break;
            default:
                TryEnqueue(ServerFrames.Error(RealtimeErrors.MessageInvalid, RealtimeProtocol.ReservedMessages.Contains(message.Type)
                    ? $"{message.Type} is reserved for a later version."
                    : "The type must be auth, subscribe, unsubscribe, resume, ping, presence or broadcast."));
                break;
        }
    }

    private void OnAuthTimeout()
    {
        lock (Gate)
        {
            if (_state != ConnectionState.AwaitingAuth)
            {
                return;
            }
        }

        End(RealtimeErrors.AuthRequired, RealtimeCloseCodes.Credential, $"No auth message arrived within {Options.AuthTimeout.TotalSeconds:0} seconds.");
    }

    // ---------------------------------------------------------------- auth, renew, recheck

    private async Task AuthAsync(ClientMessage message)
    {
        _authTimer?.Dispose();
        if (!message.TryGetString("token", out var token))
        {
            End(RealtimeErrors.MessageInvalid, RealtimeCloseCodes.Credential, "token must be a string.");
            return;
        }

        lock (Gate)
        {
            _state = ConnectionState.Checking;
            _checkInFlight = true;
            _buffer.Clear();
        }

        // The join barrier: in the project entry first (the dispatcher now buffers this project's control events for
        // us), then the head, then the check, then the buffer replayed over the checked caller.
        _entry = _services.Registry.Join(this);
        var head = await _services.Log.GetHeadAsync(_lifetime.Token).ConfigureAwait(false);
        var caller = token is null ? ConnectionCaller.Guest : await CheckAsync(token).ConfigureAwait(false);
        if (caller is null)
        {
            return;
        }

        var refusal = _services.Registry.TrySignIn(_entry, caller.CredentialKey);
        if (refusal != SlotRefusal.None)
        {
            End(RealtimeErrors.ConnectionLimit, RealtimeCloseCodes.Limited, refusal == SlotRefusal.Project
                ? "The project already holds the most realtime connections allowed."
                : "This credential already holds the most realtime connections allowed.");
            return;
        }

        lock (Gate)
        {
            _signedIn = true;
            _credentialKey = caller.CredentialKey;

            // Moved with the sign in, so a connection that Settle ends leaves the gauge as it joined it.
            _services.Metrics.Disconnected(PendingKind);
            _services.Metrics.Connected(caller.KindName);
            _countedAs = caller.KindName;
            _joinPosition = head;
            _cursorFloor = head;
            if (!Settle(caller, head))
            {
                return;
            }

            _state = ConnectionState.Ready;
            TryEnqueue(ServerFrames.Ready(_caller!, Options, CursorAt(Place())));
        }

        LogOpened(_services.Logger, Id, ProjectId, caller.KindName);
        _ = RecheckLoopAsync();
    }

    private async Task RenewAsync(ClientMessage message)
    {
        if (!message.TryGetString("token", out var token))
        {
            TryEnqueue(ServerFrames.Error(RealtimeErrors.MessageInvalid, "token must be a string."));
            return;
        }

        var current = Caller!;
        if (token is null != current.IsGuest)
        {
            End(RealtimeErrors.IdentityChanged, RealtimeCloseCodes.IdentityChanged, current.IsGuest
                ? "A guest connection cannot sign in; open a new connection with the token."
                : "A signed in connection cannot become a guest; open a new connection.");
            return;
        }

        lock (Gate)
        {
            _checkInFlight = true;
            _buffer.Clear();
        }

        var head = await _services.Log.GetHeadAsync(_lifetime.Token).ConfigureAwait(false);
        var renewed = token is null ? ConnectionCaller.Guest : await CheckAsync(token).ConfigureAwait(false);
        if (renewed is null)
        {
            return;
        }

        if (!renewed.SameCallerAs(current))
        {
            End(RealtimeErrors.IdentityChanged, RealtimeCloseCodes.IdentityChanged, "The new credential is for another caller.");
            return;
        }

        lock (Gate)
        {
            if (!Settle(renewed, head))
            {
                return;
            }

            TryEnqueue(ServerFrames.Ready(_caller!, Options, CursorAt(Place())));
        }
    }

    // Under the gate: replays the buffered control events after the check's head over the checked caller, installs it,
    // ends the check and arms the expiry. False when the connection closed meanwhile or the replay ended it.
    private bool Settle(ConnectionCaller caller, long head)
    {
        if (_close is not null)
        {
            return false;
        }

        // On a renew the labels stay those the log gave the current caller; the buffer below only moves them forward.
        if (_caller is { } current)
        {
            caller = caller.WithLabels(current.Labels);
        }

        foreach (var recorded in _buffer)
        {
            if (recorded.Position <= head)
            {
                continue;
            }

            var outcome = ControlEvents.Apply(caller, recorded);
            if (outcome.Ending is { } ending)
            {
                End(ending, outcome.CloseCode, EndingMessage(ending));
                return false;
            }

            caller = outcome.Caller;
        }

        _buffer.Clear();
        _checkInFlight = false;
        _caller = caller;
        _binding = ResumeCursor.Binding(ProjectId, caller);
        ArmExpiry(caller.ExpiresAt);
        return true;
    }

    // Runs the owning module's check, or ends the connection with its refusal and answers null.
    private async Task<ConnectionCaller?> CheckAsync(string token)
    {
        var check = _services.CheckFor(token);
        if (check is null)
        {
            Refuse(CredentialErrors.TokenInvalid.Code, "The token is not an access token, a server key or an agent token.", null);
            return null;
        }

        CredentialCheckResult result;
        try
        {
            result = await check.CheckAsync(token, ProjectId, ClientIp, _lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogCheckFailed(_services.Logger, exception, Id);
            End(RealtimeErrors.Restarting, RealtimeCloseCodes.Restarting, "The credential could not be checked right now.");
            return null;
        }

        if (result.Credential is not { } checkedCredential)
        {
            Refuse(result.RefusalCode ?? CredentialErrors.TokenInvalid.Code, result.RefusalDetail ?? "The credential was refused.", null);
            return null;
        }

        var caller = ConnectionCaller.From(checkedCredential, token);
        if (!caller.HasScope(ApiScopes.RealtimeRead))
        {
            Refuse(AccessErrors.ScopeRequired.Code, "This credential does not hold the scope realtime.read.", $"Use a credential that holds {ApiScopes.RealtimeRead}.");
            return null;
        }

        return caller;
    }

    private async Task RecheckLoopAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                var jitter = 0.8 + (Random.Shared.NextDouble() * 0.4);
                await Task.Delay(Options.RecheckInterval * jitter, _services.Time, _lifetime.Token).ConfigureAwait(false);
                await RecheckOnceAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The connection closed.
        }
    }

    /// <summary>Runs the credential check again (AC-12): a refusal closes; a pass may only move the expiry earlier.</summary>
    internal async Task RecheckOnceAsync()
    {
        var caller = Caller;
        if (caller?.Credential is not { } credential || IsClosing)
        {
            return;
        }

        var check = _services.CheckFor(credential);
        if (check is null)
        {
            return;
        }

        CredentialCheckResult result;
        try
        {
            result = await check.CheckAsync(credential, ProjectId, ClientIp, _lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogCheckFailed(_services.Logger, exception, Id);
            return;
        }

        lock (Gate)
        {
            // The client renewed while the old credential was being checked: the result says nothing about the new one.
            if (_caller?.Credential == credential)
            {
                ApplyRecheck(result);
            }
        }
    }

    // Under the gate.
    private void ApplyRecheck(CredentialCheckResult result)
    {
        if (result.Credential is not { } checkedCredential)
        {
            // A recheck ends the connection the way the log would (AC-11, AC-12), with the realtime code for the cause.
            var code = result.RefusalCode;
            if (code == CredentialErrors.TokenLookupsLimited.Code || code == CredentialErrors.ApiKeyLookupsLimited.Code || code == CredentialErrors.AgentTokenLookupsLimited.Code)
            {
                return;
            }

            if (code == CredentialErrors.TokenExpired.Code || code == CredentialErrors.ApiKeyExpired.Code || code == CredentialErrors.AgentTokenExpired.Code)
            {
                End(RealtimeErrors.TokenExpired, RealtimeCloseCodes.Credential, "The credential expired before a new auth message renewed it.");
            }
            else if (code == CredentialErrors.SessionEnded.Code)
            {
                End(RealtimeErrors.SessionEnded, RealtimeCloseCodes.Credential, "The session behind this connection ended.");
            }
            else
            {
                End(RealtimeErrors.CredentialRevoked, RealtimeCloseCodes.Credential, "The credential behind this connection is no longer valid.");
            }

            return;
        }

        if (_caller is { } current && checkedCredential.ExpiresAt is { } at && (current.ExpiresAt is null || at < current.ExpiresAt))
        {
            _caller = current.WithExpiry(at);
            ArmExpiry(at);
        }
    }

    // A refused credential: its code in an error message, then close 4001 (AC-2).
    private void Refuse(string code, string message, string? hint) =>
        Close(RealtimeCloseCodes.Credential, code, ServerFrames.Error(code, message, hint));

    // Under the gate.
    private void ArmExpiry(DateTimeOffset? expiresAt)
    {
        _expiryTimer?.Dispose();
        _expiryTimer = null;
        if (expiresAt is not { } at || _close is not null)
        {
            return;
        }

        var due = at - _services.Time.GetUtcNow();
        if (due <= TimeSpan.Zero)
        {
            End(RealtimeErrors.TokenExpired, RealtimeCloseCodes.Credential, "The credential expired.");
            return;
        }

        _expiryTimer = _services.Time.CreateTimer(_ => OnExpiry(), null, due < MaxExpiryWait ? due : MaxExpiryWait, Timeout.InfiniteTimeSpan);
    }

    private void OnExpiry()
    {
        lock (Gate)
        {
            if (_caller?.ExpiresAt is { } at && at <= _services.Time.GetUtcNow())
            {
                End(RealtimeErrors.TokenExpired, RealtimeCloseCodes.Credential, "The credential expired before a new auth message renewed it.");
            }
            else
            {
                ArmExpiry(_caller?.ExpiresAt);
            }
        }
    }

    /// <summary>Frees the timers and the lifetime token; called once the connection has closed.</summary>
    public void Dispose()
    {
        _lifetime.Dispose();
        DisposeTimers();
    }

    private void DisposeTimers()
    {
        lock (Gate)
        {
            _authTimer?.Dispose();
            _expiryTimer?.Dispose();
            _expiryTimer = null;
        }
    }

    // ---------------------------------------------------------------- the dispatcher's side

    /// <summary>
    /// A control event of this connection's project (the dispatcher calls it in log order): buffered while a check is
    /// in flight, and applied to the current caller when signed in after its join position.
    /// </summary>
    public void OnControlEvent(RecordedEvent recorded)
    {
        lock (Gate)
        {
            if (_close is not null)
            {
                return;
            }

            if (_checkInFlight)
            {
                if (_buffer.Count >= MaxBuffered)
                {
                    End(RealtimeErrors.Restarting, RealtimeCloseCodes.Restarting, "Too many changes arrived while the credential was being checked.");
                    return;
                }

                _buffer.Add(recorded);
            }

            if (_caller is not { } caller || recorded.Position <= _joinPosition)
            {
                return;
            }

            var outcome = ControlEvents.Apply(caller, recorded);
            if (outcome.Ending is { } ending)
            {
                End(ending, outcome.CloseCode, EndingMessage(ending));
                return;
            }

            if (!ReferenceEquals(outcome.Caller, caller))
            {
                _caller = outcome.Caller;
                if (outcome.Caller.ExpiresAt != caller.ExpiresAt)
                {
                    ArmExpiry(outcome.Caller.ExpiresAt);
                }
            }
        }
    }

    /// <summary>
    /// Sends one event to the subscriptions of this connection that are still live, when the connection is ready and
    /// joined before the event: the shared <paramref name="body"/> wrapped with the matching IDs and this connection's
    /// cursor at <paramref name="position"/>. While a resume replays, the frame is held instead (spec 0046, AC-9).
    /// </summary>
    public bool Deliver(long position, IReadOnlyList<Subscription> subscriptions, byte[] body)
    {
        lock (Gate)
        {
            if (_state != ConnectionState.Ready || _close is not null || position <= _joinPosition || position <= _replayedTo)
            {
                return false;
            }

            var ids = new List<string>(subscriptions.Count);
            foreach (var subscription in subscriptions)
            {
                if (_subscriptions.TryGetValue(subscription.Id, out var live) && ReferenceEquals(live, subscription))
                {
                    ids.Add(subscription.Id);
                }
            }

            if (ids.Count == 0)
            {
                return false;
            }

            var frame = ServerFrames.Event(ids, body, CursorAt(position));
            if (_resume == ResumeState.Replaying)
            {
                return Hold(position, frame, unsubscribed: false);
            }

            if (!TryEnqueue(frame))
            {
                return false;
            }

            _cursorFloor = Math.Max(_cursorFloor, position);
            return true;
        }
    }

    /// <summary>Whether the connection is signed in and joined before <paramref name="position"/>.</summary>
    public bool Accepts(long position)
    {
        lock (Gate)
        {
            return _state == ConnectionState.Ready && _close is null && position > _joinPosition && position > _replayedTo;
        }
    }

    /// <summary>
    /// What the stats count reads (spec 0050, AC-1), taken together under this connection's gate: whether it is ready
    /// with no close pending, and then its caller kind and subscription count (data and room channels alike).
    /// </summary>
    public ConnectionSnapshot Snapshot()
    {
        lock (Gate)
        {
            return _state == ConnectionState.Ready && _close is null && _caller is { } caller
                ? new ConnectionSnapshot(true, caller.KindName, _subscriptions.Count)
                : new ConnectionSnapshot(false, null, 0);
        }
    }

    /// <summary>The live subscriptions, for the dispatcher's checks after a migration.</summary>
    public IReadOnlyList<Subscription> Subscriptions()
    {
        lock (Gate)
        {
            return [.. _subscriptions.Values];
        }
    }

    /// <summary>Ends one subscription because its channel went away (AC-13). Call under the project entry's gate.</summary>
    public void EndSubscription(ProjectEntry entry, Subscription subscription, string reason)
    {
        lock (Gate)
        {
            if (!_subscriptions.TryGetValue(subscription.Id, out var live) || !ReferenceEquals(live, subscription))
            {
                return;
            }

            _subscriptions.Remove(subscription.Id);
            entry.RemoveSubscription(this, subscription);
            _services.Metrics.Unsubscribed(subscription.Name.MetricName);
            var frame = ServerFrames.Unsubscribed(subscription.Id, reason);
            if (_resume == ResumeState.Replaying)
            {
                Hold(0, frame, unsubscribed: true);
            }
            else
            {
                TryEnqueue(frame);
            }
        }
    }

    private static string EndingMessage(ErrorDefinition ending) => ending.Code switch
    {
        "realtime.session_ended" => "The session behind this connection ended.",
        "realtime.credential_revoked" => "The credential behind this connection was revoked.",
        "realtime.project_gone" => "The project was deleted.",
        _ => ending.Description,
    };

    private static string Truncate(string reason) => Encoding.UTF8.GetByteCount(reason) <= 123 ? reason : reason[..60];

    [LoggerMessage(Level = LogLevel.Debug, Message = "Realtime connection {ConnectionId} opened in {ProjectId} as {Caller}.")]
    private static partial void LogOpened(ILogger logger, Guid connectionId, ProjectId projectId, string caller);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Realtime connection {ConnectionId} in {ProjectId} ({Caller}) closed with {CloseCode} holding {Subscriptions} subscriptions.")]
    private static partial void LogClosed(ILogger logger, Guid connectionId, ProjectId projectId, string caller, int closeCode, int subscriptions);

    [LoggerMessage(Level = LogLevel.Error, Message = "Realtime connection {ConnectionId} failed.")]
    private static partial void LogFailed(ILogger logger, Exception exception, Guid connectionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "A credential check for realtime connection {ConnectionId} failed.")]
    private static partial void LogCheckFailed(ILogger logger, Exception exception, Guid connectionId);
}
