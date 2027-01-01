using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Orvano.Executor.Docker;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Sandbox;

/// <summary>One complete log line from a run container: Docker's time for it, its stream and its text (cut at the line cap).</summary>
internal readonly record struct RunLogLine(DateTimeOffset At, string Stream, string Text);

/// <summary>
/// Turns Docker's multiplexed log frames into lines (spec 0062, AC-12). With <c>timestamps=true</c> Docker writes one
/// frame per log message: an 8 byte header (stream 1 stdout or 2 stderr, three zero bytes, the big endian length), then
/// the message's RFC 3339 time, a space and its text, normally ending in a newline. A message without one (Docker splits
/// very long lines) continues the stream's pending line. A line longer than the cap keeps its first bytes only.
/// </summary>
internal sealed class RunLogParser(int maxLineBytes)
{
    private readonly Pending _stdout = new();
    private readonly Pending _stderr = new();

    /// <summary>Reads frames from <paramref name="stream"/> until it ends, handing each complete line to <paramref name="line"/>.</summary>
    public async Task ReadAsync(Stream stream, Action<RunLogLine> line, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(line);
        var header = new byte[8];
        while (await ReadExactAsync(stream, header, ct))
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(4));
            if (size > 16 * 1024 * 1024)
            {
                // Not a frame Docker writes: stop reading rather than allocate it.
                return;
            }

            var payload = new byte[size];
            if (!await ReadExactAsync(stream, payload, ct))
            {
                return;
            }

            Frame(header[0], payload, line);
        }
    }

    /// <summary>Takes one frame's payload for stream <paramref name="kind"/> (1 stdout, 2 stderr; anything else is ignored).</summary>
    public void Frame(byte kind, ReadOnlySpan<byte> payload, Action<RunLogLine> line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (kind is not (1 or 2))
        {
            return;
        }

        var pending = kind == 2 ? _stderr : _stdout;
        var name = kind == 2 ? "stderr" : "stdout";
        var space = payload.IndexOf((byte)' ');
        var at = DateTimeOffset.UtcNow;
        var text = payload;
        if (space > 0 && TryParseTime(payload[..space], out var parsed))
        {
            at = parsed;
            text = payload[(space + 1)..];
        }
        foreach (var b in text)
        {
            if (b == (byte)'\n')
            {
                line(new RunLogLine(pending.At ?? at, name, pending.Take()));
                continue;
            }

            pending.At ??= at;
            if (pending.Bytes.Count < maxLineBytes)
            {
                pending.Bytes.Add(b);
            }
        }
    }

    /// <summary>Hands out the lines still pending when the stream ended without their newline.</summary>
    public void Flush(Action<RunLogLine> line)
    {
        ArgumentNullException.ThrowIfNull(line);
        foreach (var (pending, name) in new[] { (_stdout, "stdout"), (_stderr, "stderr") })
        {
            if (pending.Bytes.Count > 0)
            {
                line(new RunLogLine(pending.At ?? DateTimeOffset.UtcNow, name, pending.Take()));
            }
        }
    }

    /// <summary>Parses Docker's RFC 3339 time with up to nine fraction digits (.NET reads seven).</summary>
    public static bool TryParseTime(ReadOnlySpan<byte> text, out DateTimeOffset at)
    {
        at = default;
        if (text.Length is < 20 or > 40)
        {
            return false;
        }

        var value = Encoding.ASCII.GetString(text);
        var dot = value.IndexOf('.', StringComparison.Ordinal);
        if (dot > 0)
        {
            var end = dot + 1;
            while (end < value.Length && char.IsAsciiDigit(value[end]))
            {
                end++;
            }

            var digits = value[(dot + 1)..end];
            value = value[..(dot + 1)] + (digits.Length > 7 ? digits[..7] : digits) + value[end..];
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out at);
    }

    /// <summary>The <c>since</c> text for Docker: Unix seconds and nine fraction digits.</summary>
    public static string Since(DateTimeOffset at)
    {
        var ticks = at.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks;
        var seconds = ticks / TimeSpan.TicksPerSecond;
        var nanos = ticks % TimeSpan.TicksPerSecond * 100;
        return seconds.ToString(CultureInfo.InvariantCulture) + "." + nanos.ToString("D9", CultureInfo.InvariantCulture);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var filled = 0;
        while (filled < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(filled), ct);
            if (n == 0)
            {
                return false;
            }

            filled += n;
        }

        return true;
    }

    private sealed class Pending
    {
        public List<byte> Bytes { get; } = [];

        public DateTimeOffset? At { get; set; }

        public string Take()
        {
            // A cut can split a character: leave out its incomplete last bytes rather than grow the line by a U+FFFD.
            var end = Bytes.Count;
            var lead = end - 1;
            while (lead >= 0 && lead > end - 4 && (Bytes[lead] & 0xC0) == 0x80)
            {
                lead--;
            }

            if (lead >= 0 && Bytes[lead] >= 0xC0)
            {
                var size = Bytes[lead] >= 0xF0 ? 4 : Bytes[lead] >= 0xE0 ? 3 : 2;
                if (end - lead < size)
                {
                    end = lead;
                }
            }

            var text = Encoding.UTF8.GetString([.. Bytes[..end]]).TrimEnd('\r');
            Bytes.Clear();
            At = null;
            return text;
        }
    }
}

/// <summary>What one call's capture holds when it ends.</summary>
internal sealed record CallLogs(IReadOnlyList<SandboxLogLine> Lines, int Dropped, bool Complete);

/// <summary>
/// The log lines of one call (spec 0062, AC-12): on each stream, the lines between the call's start and end markers,
/// without the markers and without one empty line just before an end marker (the shim's own newline). Lines before the
/// start marker belong to no call; on a cold start they are kept aside, and a start that fails answers them instead.
/// At most <paramref name="maxBytes"/> of text and <paramref name="maxLines"/> lines are kept; every line past either
/// counts as dropped.
/// </summary>
internal sealed class CallLogCapture(string nonce, int maxBytes, int maxLines, bool keepStartup)
{
    /// <summary>The most lines one call keeps (spec 0062, AC-12).</summary>
    public const int MaxLines = 1000;

    private readonly Lock _lock = new();
    private readonly string _start = SandboxCallMarkers.Start(nonce);
    private readonly string _end = SandboxCallMarkers.End(nonce);
    private readonly Dictionary<string, Phase> _phases = new(StringComparer.Ordinal) { ["stdout"] = Phase.Waiting, ["stderr"] = Phase.Waiting };
    private readonly Dictionary<string, RunLogLine?> _heldEmpty = new(StringComparer.Ordinal) { ["stdout"] = null, ["stderr"] = null };
    private readonly List<SandboxLogLine> _lines = [];
    private readonly List<SandboxLogLine> _startup = [];
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _bytes;
    private int _startupBytes;
    private int _dropped;
    private int _startupDropped;
    private bool _restarted;
    private bool _streamEnded;

    private enum Phase
    {
        Waiting,
        Open,
        Closed,
    }

    /// <summary>Completes when both streams have seen their end marker.</summary>
    public Task Closed => _closed.Task;

    /// <summary>Completes when the container's log stream ended for good.</summary>
    public Task Ended => _ended.Task;

    public void Accept(RunLogLine line)
    {
        lock (_lock)
        {
            if (!_phases.TryGetValue(line.Stream, out var phase))
            {
                return;
            }

            if (line.Text == _start)
            {
                if (phase == Phase.Waiting)
                {
                    _phases[line.Stream] = Phase.Open;
                }

                return;
            }

            if (line.Text == _end)
            {
                if (phase == Phase.Open)
                {
                    _heldEmpty[line.Stream] = null;
                    _phases[line.Stream] = Phase.Closed;
                    if (_phases.Values.All(p => p == Phase.Closed))
                    {
                        _closed.TrySetResult();
                    }
                }

                return;
            }

            if (phase == Phase.Waiting)
            {
                if (keepStartup)
                {
                    Keep(_startup, line, ref _startupBytes, ref _startupDropped);
                }

                return;
            }

            if (phase == Phase.Closed)
            {
                return;
            }

            if (_heldEmpty[line.Stream] is { } held)
            {
                _heldEmpty[line.Stream] = null;
                Keep(_lines, held, ref _bytes, ref _dropped);
            }

            if (line.Text.Length == 0)
            {
                _heldEmpty[line.Stream] = line;
                return;
            }

            Keep(_lines, line, ref _bytes, ref _dropped);
        }
    }

    /// <summary>The follow broke and started again: a line may be missing.</summary>
    public void Restarted()
    {
        lock (_lock)
        {
            _restarted = true;
        }
    }

    /// <summary>The container's log stream ended (the container stopped).</summary>
    public void StreamEnded()
    {
        lock (_lock)
        {
            _streamEnded = true;
            foreach (var (stream, held) in _heldEmpty.ToList())
            {
                if (held is { } line)
                {
                    _heldEmpty[stream] = null;
                    Keep(_lines, line, ref _bytes, ref _dropped);
                }
            }
        }

        _ended.TrySetResult();
    }

    /// <summary>
    /// The call's logs. When the call never reached its start marker and <paramref name="startFailed"/>, the startup lines
    /// instead. Complete when both end markers were seen or the stream ended, the follow never broke and nothing dropped.
    /// </summary>
    public CallLogs Result(bool startFailed)
    {
        lock (_lock)
        {
            var opened = _phases.Values.Any(p => p != Phase.Waiting);
            var (lines, dropped) = startFailed && !opened ? (_startup, _startupDropped) : (_lines, _dropped);
            var finished = _phases.Values.All(p => p == Phase.Closed) || _streamEnded;
            return new CallLogs([.. lines], dropped, finished && !_restarted && dropped == 0);
        }
    }

    private void Keep(List<SandboxLogLine> list, RunLogLine line, ref int bytes, ref int dropped)
    {
        var size = Encoding.UTF8.GetByteCount(line.Text);
        if (list.Count >= maxLines || bytes + size > maxBytes)
        {
            dropped++;
            return;
        }

        bytes += size;
        list.Add(new SandboxLogLine(line.At, line.Stream, line.Text));
    }
}

/// <summary>
/// Follows one run container's log for its whole life (spec 0062, AC-12) and hands each line to the call in progress;
/// output while no call is in progress is dropped. A follow that ends while the container still runs starts again with
/// <c>since</c> at the last line's time, and the call in progress is marked incomplete. A site instance (spec 0082,
/// AC-12) passes <c>always</c>, which gets every line, and <c>ended</c>, called once when the container stops.
/// </summary>
internal sealed class RunLogFollower(
    DockerClient docker, string container, int maxLineBytes, ILogger logger, Action<RunLogLine>? always = null, Action? ended = null) : IDisposable
{
    private static readonly TimeSpan RestartPause = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MaxInspectPause = TimeSpan.FromSeconds(5);

    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private CallLogCapture? _current;
    private bool _ended;
    private int _started;

    /// <summary>Starts following, once.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
        {
            _ = Task.Run(() => FollowAsync(_stop.Token), CancellationToken.None);
        }
    }

    /// <summary>Makes <paramref name="capture"/> the call in progress.</summary>
    public void Begin(CallLogCapture capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        lock (_lock)
        {
            _current = capture;
            if (_ended)
            {
                capture.StreamEnded();
            }
        }
    }

    /// <summary>Ends <paramref name="capture"/>: later lines no longer reach it.</summary>
    public void End(CallLogCapture capture)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_current, capture))
            {
                _current = null;
            }
        }
    }

    public void Dispose()
    {
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already stopped.
        }
    }

    private async Task FollowAsync(CancellationToken stop)
    {
        // Docker orders each stream by time, but not the two against each other, so everything here is per stream.
        var last = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var floor = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var parser = new RunLogParser(maxLineBytes);
        void Deliver(RunLogLine line)
        {
            if (floor.TryGetValue(line.Stream, out var seen) && line.At <= seen)
            {
                // Delivered before the follow broke: a follow again starts at or before it.
                return;
            }

            last[line.Stream] = line.At;
            always?.Invoke(line);
            lock (_lock)
            {
                _current?.Accept(line);
            }
        }

        try
        {
            while (!stop.IsCancellationRequested)
            {
                string reason;
                try
                {
                    // Again from the earlier of the two streams' last lines, or from the start while a stream has none.
                    var since = last.Count == 2 ? RunLogParser.Since(last.Values.Min()) : null;
                    await using var stream = await docker.FollowLogsAsync(container, stop, timestamps: true, since: since);
                    await parser.ReadAsync(stream, Deliver, stop);
                    reason = "the stream ended";
                }
                catch (Exception e) when (e is IOException or DockerException or DockerUnavailableException or HttpRequestException)
                {
                    reason = e.GetType().Name;
                }

                if (stop.IsCancellationRequested)
                {
                    return;
                }

                if (!await IsRunningAsync(stop))
                {
                    parser.Flush(Deliver);
                    return;
                }

                logger.RunLogRestarted(container, reason);
                foreach (var (stream, at) in last)
                {
                    floor[stream] = at;
                }

                // A line cut off by the break is lost, and the call in progress says so.
                parser = new RunLogParser(maxLineBytes);
                lock (_lock)
                {
                    _current?.Restarted();
                }

                await Task.Delay(RestartPause, stop);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The container is gone.
        }
        finally
        {
            lock (_lock)
            {
                _ended = true;
                _current?.StreamEnded();
            }

            var stopped = _stop.IsCancellationRequested;
            _stop.Dispose();
            if (!stopped)
            {
                ended?.Invoke();
            }
        }
    }

    /// <summary>Whether the container still runs, asked until Docker answers: no answer never means it ended.</summary>
    private async Task<bool> IsRunningAsync(CancellationToken stop)
    {
        var pause = RestartPause;
        while (true)
        {
            try
            {
                return (await docker.InspectContainerAsync(container, size: false, stop))?.State is { Running: true };
            }
            catch (Exception e) when (e is DockerException or DockerUnavailableException)
            {
                await Task.Delay(pause, stop);
                pause = pause * 2 < MaxInspectPause ? pause * 2 : MaxInspectPause;
            }
        }
    }
}
