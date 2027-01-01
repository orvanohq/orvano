using System.Buffers.Binary;
using System.Text;
using Orvano.Executor.Sandbox;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>Docker's log framing and a call's log capture (spec 0062, AC-12).</summary>
public sealed class RunLogTests
{
    private const string Nonce = "0123456789abcdef0123456789abcdef";
    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Frames_become_lines_per_stream_with_their_docker_time()
    {
        var bytes = Frames(
            (1, "2026-12-12T10:00:00.123456789Z hello\n"),
            (2, "2026-12-12T10:00:01.5Z oops\n"),
            (1, "2026-12-12T10:00:02.000000001Z par"),
            (1, "2026-12-12T10:00:02.000000002Z tial\n"));
        var lines = new List<RunLogLine>();

        await new RunLogParser(8192).ReadAsync(new MemoryStream(bytes), lines.Add, CancellationToken.None);

        Assert.Equal(["stdout:hello", "stderr:oops", "stdout:partial"], lines.Select(l => $"{l.Stream}:{l.Text}"));
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 10, 0, 0, 123, TimeSpan.Zero).AddTicks(4567), lines[0].At);
        Assert.Equal(T0.AddSeconds(2), lines[2].At);
    }

    [Fact]
    public async Task A_truncated_frame_ends_the_read_and_flush_hands_out_the_pending_line()
    {
        var bytes = Frames((1, "2026-12-12T10:00:00Z no newline"), (1, "2026-12-12T10:00:01Z cut"));
        var lines = new List<RunLogLine>();
        var parser = new RunLogParser(8192);

        await parser.ReadAsync(new MemoryStream(bytes[..^2]), lines.Add, CancellationToken.None);
        Assert.Empty(lines);
        parser.Flush(lines.Add);

        Assert.Equal(["no newline"], lines.Select(l => l.Text));
    }

    [Fact]
    public void A_line_past_the_line_cap_keeps_its_first_bytes()
    {
        var lines = new List<RunLogLine>();
        var parser = new RunLogParser(256);

        parser.Frame(1, Encoding.UTF8.GetBytes("2026-12-12T10:00:00Z " + new string('x', 1000) + "\n"), lines.Add);

        Assert.Equal(new string('x', 256), Assert.Single(lines).Text);
    }

    [Fact]
    public void A_cut_never_splits_a_character()
    {
        var lines = new List<RunLogLine>();

        new RunLogParser(257).Frame(2, Encoding.UTF8.GetBytes("2026-12-12T10:00:00Z " + new string('é', 200) + "\n"), lines.Add);

        Assert.Equal(new string('é', 128), Assert.Single(lines).Text);
    }

    [Fact]
    public void Since_is_unix_seconds_with_nine_fraction_digits()
    {
        Assert.Equal("1797069600.000000000", RunLogParser.Since(T0));
        Assert.Equal("1797069600.123456700", RunLogParser.Since(T0.AddTicks(1234567)));
    }

    [Fact]
    public void A_call_gets_only_the_lines_between_its_markers_on_each_stream()
    {
        var capture = Capture();
        Feed(capture,
            ("stdout", "before the call"),
            ("stdout", SandboxCallMarkers.Start(Nonce)),
            ("stderr", SandboxCallMarkers.Start(Nonce)),
            ("stdout", "one"),
            ("stderr", "warn"),
            ("stdout", ""),
            ("stdout", "two"),
            ("stdout", ""),
            ("stdout", SandboxCallMarkers.End(Nonce)),
            ("stderr", ""),
            ("stderr", SandboxCallMarkers.End(Nonce)),
            ("stdout", "after the call"));

        var logs = capture.Result(startFailed: false);

        Assert.True(capture.Closed.IsCompleted);
        Assert.Equal(["stdout:one", "stderr:warn", "stdout:", "stdout:two"], logs.Lines.Select(l => $"{l.Stream}:{l.Line}"));
        Assert.Equal(0, logs.Dropped);
        Assert.True(logs.Complete);
    }

    [Fact]
    public void A_marker_with_another_nonce_is_an_ordinary_line()
    {
        var capture = Capture();
        const string Other = "ffffffffffffffffffffffffffffffff";
        Feed(capture,
            ("stdout", SandboxCallMarkers.Start(Nonce)),
            ("stdout", SandboxCallMarkers.End(Other)),
            ("stdout", "still mine"),
            ("stdout", SandboxCallMarkers.End(Nonce)));

        Assert.Equal([SandboxCallMarkers.End(Other), "still mine"], capture.Result(false).Lines.Select(l => l.Line));
    }

    [Fact]
    public void A_forged_end_marker_only_cuts_its_own_stream_of_its_own_call()
    {
        var capture = Capture();
        Feed(capture,
            ("stdout", SandboxCallMarkers.Start(Nonce)),
            ("stderr", SandboxCallMarkers.Start(Nonce)),
            ("stdout", "kept"),
            ("stdout", SandboxCallMarkers.End(Nonce)),
            ("stdout", "lost after the forged end"),
            ("stderr", "stderr still counts"),
            ("stdout", SandboxCallMarkers.End(Nonce)),
            ("stderr", SandboxCallMarkers.End(Nonce)));

        Assert.Equal(["kept", "stderr still counts"], capture.Result(false).Lines.Select(l => l.Line));
    }

    [Fact]
    public void Lines_past_the_byte_cap_or_the_line_cap_are_counted_as_dropped()
    {
        var bytes = new CallLogCapture(Nonce, maxBytes: 1024, maxLines: CallLogCapture.MaxLines, keepStartup: false);
        Feed(bytes, [("stdout", SandboxCallMarkers.Start(Nonce)), .. Enumerable.Repeat(("stdout", new string('a', 300)), 5),
            ("stdout", SandboxCallMarkers.End(Nonce)), ("stderr", SandboxCallMarkers.Start(Nonce)), ("stderr", SandboxCallMarkers.End(Nonce))]);
        var count = new CallLogCapture(Nonce, maxBytes: 64 * 1024, maxLines: CallLogCapture.MaxLines, keepStartup: false);
        Feed(count, [("stdout", SandboxCallMarkers.Start(Nonce)), .. Enumerable.Repeat(("stdout", "x"), 1005),
            ("stdout", SandboxCallMarkers.End(Nonce)), ("stderr", SandboxCallMarkers.Start(Nonce)), ("stderr", SandboxCallMarkers.End(Nonce))]);

        var byBytes = bytes.Result(false);
        var byCount = count.Result(false);

        Assert.Equal(3, byBytes.Lines.Count);
        Assert.Equal(2, byBytes.Dropped);
        Assert.False(byBytes.Complete);
        Assert.Equal(1000, byCount.Lines.Count);
        Assert.Equal(5, byCount.Dropped);
        Assert.False(byCount.Complete);
    }

    [Fact]
    public void A_call_without_its_end_markers_is_incomplete_until_the_stream_ends()
    {
        var capture = Capture();
        Feed(capture, ("stdout", SandboxCallMarkers.Start(Nonce)), ("stdout", "written before the timeout"), ("stdout", ""));

        Assert.False(capture.Result(false).Complete);
        capture.StreamEnded();
        var logs = capture.Result(false);

        Assert.True(capture.Ended.IsCompleted);
        Assert.True(logs.Complete);
        Assert.Equal(["written before the timeout", ""], logs.Lines.Select(l => l.Line));
    }

    [Fact]
    public void A_broken_follow_makes_the_call_incomplete()
    {
        var capture = Capture();
        Feed(capture, ("stdout", SandboxCallMarkers.Start(Nonce)), ("stderr", SandboxCallMarkers.Start(Nonce)));
        capture.Restarted();
        Feed(capture, ("stdout", SandboxCallMarkers.End(Nonce)), ("stderr", SandboxCallMarkers.End(Nonce)));

        Assert.False(capture.Result(false).Complete);
    }

    [Fact]
    public void A_cold_start_that_fails_answers_its_startup_lines_and_a_good_one_does_not()
    {
        var failed = new CallLogCapture(Nonce, 64 * 1024, CallLogCapture.MaxLines, keepStartup: true);
        Feed(failed, ("stderr", "cannot find module"));
        var good = new CallLogCapture(Nonce, 64 * 1024, CallLogCapture.MaxLines, keepStartup: true);
        Feed(good, ("stdout", "listening"), ("stdout", SandboxCallMarkers.Start(Nonce)), ("stdout", "handled"));

        Assert.Equal(["cannot find module"], failed.Result(startFailed: true).Lines.Select(l => l.Line));
        Assert.Equal(["handled"], good.Result(startFailed: false).Lines.Select(l => l.Line));
        Assert.Empty(Capture().Result(startFailed: true).Lines);
    }

    [Fact]
    public void Startup_lines_that_did_not_fit_count_only_where_the_startup_lines_are_answered()
    {
        var good = new CallLogCapture(Nonce, maxBytes: 1024, maxLines: 2, keepStartup: true);
        Feed(good, ("stdout", "one"), ("stdout", "two"), ("stdout", "three"),
            ("stdout", SandboxCallMarkers.Start(Nonce)), ("stderr", SandboxCallMarkers.Start(Nonce)),
            ("stdout", "handled"),
            ("stdout", SandboxCallMarkers.End(Nonce)), ("stderr", SandboxCallMarkers.End(Nonce)));
        var failed = new CallLogCapture(Nonce, maxBytes: 1024, maxLines: 2, keepStartup: true);
        Feed(failed, ("stdout", "one"), ("stdout", "two"), ("stdout", "three"));
        failed.StreamEnded();

        var call = good.Result(startFailed: false);
        Assert.Equal((0, true), (call.Dropped, call.Complete));
        var start = failed.Result(startFailed: true);
        Assert.Equal((1, false), (start.Dropped, start.Complete));
    }

    private static CallLogCapture Capture() => new(Nonce, 64 * 1024, CallLogCapture.MaxLines, keepStartup: false);

    private static void Feed(CallLogCapture capture, params (string Stream, string Text)[] lines)
    {
        var at = T0;
        foreach (var (stream, text) in lines)
        {
            at = at.AddMilliseconds(1);
            capture.Accept(new RunLogLine(at, stream, text));
        }
    }

    private static byte[] Frames(params (byte Kind, string Payload)[] frames)
    {
        var output = new MemoryStream();
        foreach (var (kind, payload) in frames)
        {
            var bytes = Encoding.UTF8.GetBytes(payload);
            var header = new byte[8];
            header[0] = kind;
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)bytes.Length);
            output.Write(header);
            output.Write(bytes);
        }

        return output.ToArray();
    }
}
