using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Mcp;

/// <summary>
/// Relays JSON-RPC lines from stdin to <c>&lt;instance&gt;/mcp</c> and its answers to stdout (spec 0072, AC-8 to AC-16).
/// The CLI never changes a message's bytes: <c>/mcp</c> is the only place a tool, resource or prompt runs. One reader
/// task reads stdin and never waits on stdout or an issue; each relayed message is its own task, at most
/// <see cref="MaxInFlight"/> at once; one writer task writes every stdout line whole.
/// </summary>
internal sealed class McpRelay : IDisposable
{
    /// <summary>The longest line taken: the highest <c>Ai:Mcp:MaxRequestBytes</c> (AC-11).</summary>
    public const int MaxLineBytes = 16 * 1024 * 1024;

    /// <summary>Requests sent at once (AC-14).</summary>
    public const int MaxInFlight = 16;

    /// <summary>The bytes of lines waiting for a slot or for stdout past which the reader pauses (AC-14).</summary>
    public const long MaxWaitingBytes = 64L * 1024 * 1024;

    /// <summary>The longest <c>Ai:Mcp:ToolTimeout</c> plus one minute (AC-13).</summary>
    public static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(11);

    /// <summary>How long the end of input waits for answers in flight (AC-10).</summary>
    public static readonly TimeSpan DrainBudget = TimeSpan.FromSeconds(5);

    /// <summary>The revokes' budget after the end of input, and after an interrupt (AC-10).</summary>
    public static readonly TimeSpan RevokeBudget = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan InterruptRevokeBudget = TimeSpan.FromMilliseconds(1500);

    private const string ToolCallSuffix = "The call may or may not have run: check before you call it again.";

    private readonly CliHost _host;
    private readonly Instance _instance;
    private readonly SessionToken _session;
    private readonly Action<string> _say;
    private readonly Channel<byte[]> _out = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly ConcurrentDictionary<string, Flight> _flights = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _sends = new();
    private readonly SemaphoreSlim _slots = new(MaxInFlight, MaxInFlight);
    private readonly ByteBudget _waiting = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly TaskCompletionSource<Stop> _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile string? _protocolVersion;
    private volatile bool _ended;
    private int _introduced;
    private bool _tookLine;

    public McpRelay(CliHost host, Instance instance, SessionToken session, Action<string> say)
    {
        _host = host;
        _instance = instance;
        _session = session;
        _say = say;
    }

    private enum Stop
    {
        EndOfInput,
        OutputClosed,
        SessionEnded,
    }

    /// <summary>Serves until the end of input, a closed stdout, an ended session or <paramref name="interrupt"/>; answers the exit code.</summary>
    public async Task<int> RunAsync(CancellationToken interrupt)
    {
        var output = _host.OpenStandardOutput();
        var writer = Task.Run(() => WriteAsync(output), CancellationToken.None);
        Stop reason = Stop.EndOfInput;
        try
        {
            // The reader is never awaited: a console stdin read may not end on cancel, and the process exits anyway.
            _ = Task.Run(() => ReadAsync(_host.OpenStandardInput()), CancellationToken.None);
            reason = await _stop.Task.WaitAsync(interrupt).ConfigureAwait(false);
            if (reason != Stop.SessionEnded)
            {
                // Answers already in flight may still arrive and be written (AC-10).
                // A real wait: the answers in flight are what it waits for.
                await Task.WhenAny(Task.WhenAll(_sends.Keys), Task.Delay(DrainBudget, interrupt)).ConfigureAwait(false);
                interrupt.ThrowIfCancellationRequested();
            }

            _stopping.Cancel();
            _out.Writer.TryComplete();
            await Task.WhenAny(writer, Task.Delay(TimeSpan.FromSeconds(1), interrupt)).ConfigureAwait(false);
            return reason == Stop.SessionEnded ? ExitCodes.NotSignedIn : ExitCodes.Done;
        }
        finally
        {
            _stopping.Cancel();
            _out.Writer.TryComplete();
            await _session.RevokeAllAsync(interrupt.IsCancellationRequested ? InterruptRevokeBudget : RevokeBudget).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _stopping.Dispose();
        _slots.Dispose();
    }

    private void Finish(Stop reason) => _stop.TrySetResult(reason);

    // AC-12: one writer, each line whole and flushed; a failed write is a closed stdout (AC-10).
    private async Task WriteAsync(Stream output)
    {
        var newline = new[] { (byte)'\n' };
        var open = true;
        await foreach (var line in _out.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            _waiting.Release(line.Length);
            if (!open)
            {
                continue;
            }

            try
            {
                var whole = new byte[line.Length + 1];
                line.CopyTo(whole, 0);
                newline.CopyTo(whole, line.Length);
                await output.WriteAsync(whole).ConfigureAwait(false);
                await output.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or NotSupportedException)
            {
                open = false;
                Finish(Stop.OutputClosed);
            }
        }
    }

    private void Write(byte[] line)
    {
        // AC-9: once the session ended, nothing more is answered.
        if (_ended)
        {
            return;
        }

        _waiting.Add(line.Length);
        if (!_out.Writer.TryWrite(line))
        {
            _waiting.Release(line.Length);
        }
    }

    // AC-11: lines of bytes ended by \n, a \r before it and a first byte order mark dropped, at most MaxLineBytes each.
    private async Task ReadAsync(Stream input)
    {
        try
        {
            var buffer = new byte[64 * 1024];
            var line = new MemoryStream();
            var tooLong = false;
            while (!_stopping.IsCancellationRequested && !_ended)
            {
                var read = await input.ReadAsync(buffer, _stopping.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    if (line.Length > 0 || tooLong)
                    {
                        await TakeAsync(line, tooLong).ConfigureAwait(false);
                    }

                    break;
                }

                var start = 0;
                for (var i = 0; i < read; i++)
                {
                    if (buffer[i] != (byte)'\n')
                    {
                        continue;
                    }

                    Append(line, buffer.AsSpan(start, i - start), ref tooLong);
                    start = i + 1;
                    await TakeAsync(line, tooLong).ConfigureAwait(false);
                    tooLong = false;
                    line.SetLength(0);
                    if (_ended || _stopping.IsCancellationRequested)
                    {
                        return;
                    }
                }

                Append(line, buffer.AsSpan(start, read - start), ref tooLong);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // A broken stdin is the end of input.
        }

        Finish(Stop.EndOfInput);
    }

    private static void Append(MemoryStream line, ReadOnlySpan<byte> bytes, ref bool tooLong)
    {
        if (tooLong)
        {
            return;
        }

        // One byte of room for the \r a line may end with.
        if (line.Length + bytes.Length > MaxLineBytes + 1)
        {
            tooLong = true;
            line.SetLength(0);
            return;
        }

        line.Write(bytes);
    }

    private Task TakeAsync(MemoryStream line, bool tooLong)
    {
        var isFirst = !_tookLine;
        _tookLine = true;
        if (tooLong)
        {
            Answer(McpLine.TooLong());
            return Task.CompletedTask;
        }

        var bytes = line.ToArray().AsSpan();
        if (isFirst && bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            bytes = bytes[3..];
        }

        if (bytes.EndsWith((ReadOnlySpan<byte>)[(byte)'\r']))
        {
            bytes = bytes[..^1];
        }

        if (bytes.Length > MaxLineBytes)
        {
            Answer(McpLine.TooLong());
            return Task.CompletedTask;
        }

        if (bytes.Trim(" \t\r"u8).IsEmpty)
        {
            return Task.CompletedTask;
        }

        return DispatchAsync(McpLine.Classify(bytes.ToArray()));
    }

    private void Answer(McpLine refused) => Write(JsonRpc.Error(refused.Id, refused.ErrorCode, refused.ErrorMessage ?? "Invalid request."));

    private async Task DispatchAsync(McpLine line)
    {
        switch (line.Kind)
        {
            case McpLineKind.Refused:
                Answer(line);
                return;
            case McpLineKind.Response:
                return;
            case McpLineKind.Cancel:
                // AC-14: a cancel for a request in flight or waiting aborts it, and it is never answered.
                if (line.Id is not null && _flights.TryGetValue(line.Id, out var flight))
                {
                    flight.Cancel();
                }

                return;
        }

        if (line.Kind == McpLineKind.Request)
        {
            var flight = new Flight(_stopping.Token);
            if (!_flights.TryAdd(line.Id!, flight))
            {
                flight.Dispose();
                Write(JsonRpc.Error(line.Id, McpLine.InvalidRequest, "Invalid request: this id is already in flight."));
                return;
            }

            await SendLaterAsync(line, flight).ConfigureAwait(false);
            return;
        }

        await SendLaterAsync(line, new Flight(_stopping.Token)).ConfigureAwait(false);
    }

    private async Task SendLaterAsync(McpLine line, Flight flight)
    {
        if (Interlocked.Exchange(ref _introduced, 1) == 0)
        {
            _session.Introduce(line.ClientName);
        }

        // AC-14: the reader pauses only while the waiting bytes pass the limit.
        await _waiting.WaitBelowAsync(MaxWaitingBytes, _stopping.Token).ConfigureAwait(false);
        _waiting.Add(line.Bytes.Length);
        var send = Task.Run(() => SendAsync(line, flight));
        _sends.TryAdd(send, 0);
        _ = send.ContinueWith(done => _sends.TryRemove(done, out _), TaskScheduler.Default);
    }

    private async Task SendAsync(McpLine line, Flight flight)
    {
        var waiting = true;
        try
        {
            await _slots.WaitAsync(flight.Token).ConfigureAwait(false);
            try
            {
                _waiting.Release(line.Bytes.Length);
                waiting = false;
                await RelayAsync(line, flight).ConfigureAwait(false);
            }
            finally
            {
                _slots.Release();
            }
        }
        catch (OperationCanceledException) when (flight.Token.IsCancellationRequested)
        {
            // Canceled by the client or by the shutdown: no answer (AC-14).
        }
        catch (Exception e)
        {
            // Never the message: an exception's text could carry anything (AC-5).
            _say($"orvano mcp could not relay a {line.Method} message ({e.GetType().Name}).");
            if (line.Kind == McpLineKind.Request && !flight.Canceled)
            {
                Write(JsonRpc.Failure(line.Id, CliErrors.Unexpected($"orvano mcp failed on this message ({e.GetType().Name}).")));
            }
        }
        finally
        {
            if (waiting)
            {
                _waiting.Release(line.Bytes.Length);
            }

            if (line.Id is not null)
            {
                _flights.TryRemove(new KeyValuePair<string, Flight>(line.Id, flight));
            }

            flight.Dispose();
        }
    }

    private async Task RelayAsync(McpLine line, Flight flight)
    {
        var token = await TokenAsync(line, flight, null).ConfigureAwait(false);
        if (token is null)
        {
            return;
        }

        var answer = await PostAsync(line, token, flight).ConfigureAwait(false);
        if (answer is null)
        {
            return;
        }

        // AC-8: an issued token that ended by the server's clock is renewed, and the message, which never ran, is sent once more.
        if (_session.Issues && answer.Problem is { Status: 401, Code: "agent_token.expired" })
        {
            token = await TokenAsync(line, flight, token).ConfigureAwait(false);
            if (token is null)
            {
                return;
            }

            answer = await PostAsync(line, token, flight).ConfigureAwait(false);
            if (answer is null)
            {
                return;
            }
        }

        if (answer.Problem is { } problem)
        {
            Refused(line, problem, flight);
            return;
        }

        Answered(line, answer, flight);
    }

    // AC-4, AC-6, AC-7: the token to send, issued or renewed single flight; a failed issue answers the request.
    private async Task<HeldToken?> TokenAsync(McpLine line, Flight flight, HeldToken? failed)
    {
        try
        {
            return failed is null
                ? await _session.CurrentAsync(flight.Token).ConfigureAwait(false)
                : await _session.RenewAsync(failed, flight.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CliException or NotSentException)
        {
            var error = e is NotSentException notSent ? notSent.Error : (CliException)e;
            _say($"Could not issue the session's agent token: {error.Code}.{(string.IsNullOrWhiteSpace(error.Hint) ? "" : " " + McpText.Clean(error.Hint))}");
            if (line.Kind == McpLineKind.Request && !flight.Canceled)
            {
                Write(JsonRpc.Failure(line.Id, error));
            }

            return null;
        }
    }

    // AC-11, AC-13: one POST of the exact bytes, never retried, with its own timeout.
    private async Task<RawAnswer?> PostAsync(McpLine line, HeldToken token, Flight flight)
    {
        List<KeyValuePair<string, string>> headers = [new("Accept", "text/event-stream")];
        if (_protocolVersion is { } version)
        {
            headers.Add(new("MCP-Protocol-Version", version));
        }

        var options = new CallOptions { Retry = false, Idempotent = false, Timeout = AnswerTimeout, Headers = headers };
        using var api = new ApiClient(_host, _instance.Url, token.Value);
        try
        {
            return await api.RawAsync(HttpMethod.Post, "/mcp", () =>
            {
                var content = new ByteArrayContent(line.Bytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                return content;
            }, options, flight.Token, problems: true).ConfigureAwait(false);
        }
        catch (Exception e) when (e is CliException or NotSentException)
        {
            var error = e is NotSentException notSent ? notSent.Error : (CliException)e;
            if (line.Kind == McpLineKind.Request)
            {
                if (!flight.Canceled)
                {
                    Write(JsonRpc.Failure(line.Id, error, line.Method == "tools/call" && error.Code is "cli.network" or "cli.timeout" ? ToolCallSuffix : null));
                }
            }
            else
            {
                _say($"A {line.Method} notification was not delivered: {error.Code}.");
            }

            return null;
        }
    }

    // AC-9 and AC-12: a refusal from Orvano.
    private void Refused(McpLine line, CliException problem, Flight flight)
    {
        var ends = problem is { Status: 401, Code: "agent_token.revoked" or "agent_token.issuer_inactive" }
            || (!_session.Issues && problem is { Status: 401, Code: "agent_token.expired" });
        if (line.Kind == McpLineKind.Request)
        {
            if (!flight.Canceled)
            {
                Write(JsonRpc.Failure(line.Id, problem));
            }
        }
        else
        {
            _say($"A {line.Method} notification was refused: HTTP {problem.Status} {problem.Code}.");
        }

        if (ends && !_ended)
        {
            _ended = true;
            _say($"This session's agent token was {(problem.Code == "agent_token.revoked" ? "revoked" : "ended")}. Restart orvano mcp in your editor to start a new session.");
            foreach (var other in _flights.Values)
            {
                if (!ReferenceEquals(other, flight))
                {
                    other.Cancel();
                }
            }

            Finish(Stop.SessionEnded);
        }
    }

    // AC-12: the answer's JSON body or event stream data, each written as one line.
    private void Answered(McpLine line, RawAnswer answer, Flight flight)
    {
        if (flight.Canceled)
        {
            return;
        }

        var responded = false;
        var type = answer.Header("Content-Type") ?? "";
        IReadOnlyList<string> bodies = answer.Status == 202 || answer.Text.Length == 0
            ? []
            : type.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase)
                ? SseReader.Events(answer.Text)
                : [answer.Text.StartsWith('﻿') ? answer.Text[1..] : answer.Text];
        foreach (var body in bodies)
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                _say($"Skipped part of the answer to a {line.Method} message: it was not JSON.");
                continue;
            }

            using (document)
            {
                var root = document.RootElement;
                Write(JsonRpc.Compacted(root));
                if (line.Id is not null && IsResponseTo(root, line.Id))
                {
                    responded = true;
                    if (line.Method == "initialize" && root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
                        && result.TryGetProperty("protocolVersion", out var version) && version.ValueKind == JsonValueKind.String)
                    {
                        _protocolVersion = version.GetString();
                    }
                }
            }
        }

        if (line.Kind == McpLineKind.Request && !responded)
        {
            Write(JsonRpc.Failure(line.Id, CliErrors.Unexpected($"The MCP answer to this {line.Method} request held no response.", answer.Status)));
        }
    }

    private static bool IsResponseTo(JsonElement root, string id) =>
        root.ValueKind == JsonValueKind.Object
        && !root.TryGetProperty("method", out _)
        && (root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _))
        && root.TryGetProperty("id", out var answered)
        && answered.ValueKind is JsonValueKind.String or JsonValueKind.Number
        && answered.GetRawText() == id;

    /// <summary>One relayed message's cancel: by the client (AC-14) or by the shutdown (AC-10).</summary>
    private sealed class Flight(CancellationToken stopping) : IDisposable
    {
        private readonly CancellationTokenSource _source = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        private volatile bool _canceled;

        public CancellationToken Token => _source.Token;

        /// <summary>Whether the client canceled it, or the session ended: it is never answered.</summary>
        public bool Canceled => _canceled;

        public void Cancel()
        {
            _canceled = true;
            try
            {
                _source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already finished.
            }
        }

        public void Dispose() => _source.Dispose();
    }

    /// <summary>The bytes of lines waiting for a slot or for stdout; the reader waits while they pass a limit (AC-14).</summary>
    private sealed class ByteBudget
    {
        private readonly Lock _lock = new();
        private long _bytes;
        private TaskCompletionSource? _below;

        public void Add(long bytes)
        {
            lock (_lock)
            {
                _bytes += bytes;
            }
        }

        public void Release(long bytes)
        {
            TaskCompletionSource? wake = null;
            lock (_lock)
            {
                _bytes -= bytes;
                if (_below is not null)
                {
                    wake = _below;
                    _below = null;
                }
            }

            wake?.TrySetResult();
        }

        public async Task WaitBelowAsync(long limit, CancellationToken cancellationToken)
        {
            while (true)
            {
                Task wait;
                lock (_lock)
                {
                    if (_bytes < limit)
                    {
                        return;
                    }

                    _below ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = _below.Task;
                }

                await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
