using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Orvano.Infrastructure.Events;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0057: creating webhooks, running the consumer and the deliver jobs, and checking signatures.</summary>
internal static class WebhookTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Creates a webhook and answers its body (with the secret).</summary>
    public static async Task<JsonElement> CreateWebhookAsync(this HttpClient client, TestSession session, string project, string url, string[] events,
        string? description = null, bool? enabled = null) =>
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/webhooks", session, project,
            new { url, events, description, enabled }), Cancel), HttpStatusCode.Created, Cancel);

    /// <summary>A project named <paramref name="name"/> with a database key and a <c>posts</c> table with a text <c>title</c>.</summary>
    public static async Task<(string Project, string Key)> PostsProjectAsync(this HttpClient client, TestSession admin, string name)
    {
        var project = await client.CreateProjectIdAsync(admin, name, Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.DatabaseRead, ApiScopes.DatabaseWrite]);
        await client.MigrateAsync(admin, project, RowsTestSupport.Table("posts", ("title", "text")));
        return (project, key);
    }

    /// <summary>Runs the <c>webhooks</c> consumer once so its bookmark sits at the log's end. Call before the first event.</summary>
    public static async Task ArmWebhooksAsync(this OrvanoAppFactory host) => await host.Consumers().RunConsumerOnceAsync("webhooks", Cancel);

    /// <summary>
    /// Moves the outbox into the log, runs the consumer and then every <c>webhooks.*</c> job due at
    /// <paramref name="clock"/>'s time (the real time when null).
    /// </summary>
    public static async Task DeliverWebhooksAsync(this OrvanoAppFactory host, string owner, TimeProvider? clock = null)
    {
        await host.Relay().RelayOnceAsync(Cancel);
        ConsumerRound round;
        do
        {
            round = await host.Consumers().RunConsumerOnceAsync("webhooks", Cancel);
            Assert.NotEqual(ConsumerRound.Failed, round);
        }
        while (round == ConsumerRound.Handled);

        for (var pass = 0; pass < 200; pass++)
        {
            var due = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind LIKE 'webhooks.%' AND state = 'queued' AND run_at <= $1",
                Cancel, clock is null ? DateTimeOffset.UtcNow.AddSeconds(1) : clock.GetUtcNow());
            if (due == 0)
            {
                return;
            }

            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        throw new Xunit.Sdk.XunitException("Webhook jobs were still due after 200 rounds.");
    }

    /// <summary>The webhook's attempt rows as <c>number trigger status error response_status</c>, oldest message and try first.</summary>
    public static Task<List<string>> AttemptsAsync(string owner, string project) =>
        ColumnAsync(owner, """
            SELECT a.number || ' ' || a.trigger || ' ' || a.status || ' ' || coalesce(a.error, '-') || ' ' || coalesce(a.response_status::text, '-')
            FROM webhooks.attempts a JOIN webhooks.messages m ON m.id = a.message_id
            WHERE a.project_id = $1 ORDER BY m.created_at, m.id, a.number
            """, Cancel, Orvano.Wire.Ids.ProjectId.Parse(project, null).Value);

    /// <summary>The Standard Webhooks signature a receiver computes with <paramref name="secret"/> (<c>whsec_…</c>).</summary>
    public static string Sign(string secret, string id, string timestamp, byte[] body)
    {
        var key = Convert.FromBase64String(secret["whsec_".Length..]);
        var signed = Encoding.UTF8.GetBytes($"{id}.{timestamp}.").Concat(body).ToArray();
        return "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, signed));
    }

    /// <summary>Whether one of the header's signatures verifies with <paramref name="secret"/>.</summary>
    public static bool Verifies(this ReceivedRequest request, string secret)
    {
        var expected = Sign(secret, request.Header("webhook-id")!, request.Header("webhook-timestamp")!, request.Body);
        return request.Header("webhook-signature")!.Split(' ').Any(s => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(s), Encoding.ASCII.GetBytes(expected)));
    }

    /// <summary>The project's message rows as <c>status error response_status</c>, oldest first.</summary>
    public static Task<List<string>> MessagesAsync(string owner, string project) =>
        ColumnAsync(owner, "SELECT status || ' ' || coalesce(error, '-') || ' ' || coalesce(response_status::text, '-') FROM webhooks.messages WHERE project_id = $1 ORDER BY created_at, id",
            Cancel, Orvano.Wire.Ids.ProjectId.Parse(project, null).Value);
}

/// <summary>One request a <see cref="WebhookReceiver"/> read, raw.</summary>
/// <param name="RequestLine">The first line, such as <c>POST /hook HTTP/1.1</c>.</param>
/// <param name="Headers">Every header line, in order, names as sent.</param>
/// <param name="Body">The body bytes.</param>
public sealed record ReceivedRequest(string RequestLine, IReadOnlyList<(string Name, string Value)> Headers, byte[] Body)
{
    /// <summary>The first header with this name (any case), or null.</summary>
    public string? Header(string name) => Headers.FirstOrDefault(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>The body as JSON.</summary>
    public JsonElement Json => JsonDocument.Parse(Body).RootElement.Clone();
}

/// <summary>
/// A plain HTTP/1.1 receiver on a loopback TCP port that records every raw request and answers with the next scripted
/// status (default <c>200</c>), so a test sees exactly the bytes Orvano sent.
/// </summary>
public sealed class WebhookReceiver : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly ConcurrentQueue<Answer> _script = new();

    private sealed record Answer(int Status, string? Location, TimeSpan Delay, int HeaderBytes, byte[]? Body, IReadOnlyList<(string Name, string Value)>? Headers);

    private int _inFlight;

    public WebhookReceiver(IPAddress? address = null)
    {
        _listener = new TcpListener(address ?? IPAddress.Loopback, 0);
        _listener.Start();
        _loop = Task.Run(AcceptLoopAsync);
    }

    /// <summary>Requests read so far, in order.</summary>
    public ConcurrentQueue<ReceivedRequest> Requests { get; } = new();

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>A URL on this receiver, on <c>127.0.0.1</c> unless the listener is on IPv6.</summary>
    public string Url(string pathAndQuery = "/hook") =>
        ((IPEndPoint)_listener.LocalEndpoint).AddressFamily == AddressFamily.InterNetworkV6
            ? $"http://[::1]:{Port}{pathAndQuery}"
            : $"http://127.0.0.1:{Port}{pathAndQuery}";

    /// <summary>
    /// Answers the next request with <paramref name="status"/>, after <paramref name="delay"/>, with
    /// <paramref name="headerBytes"/> bytes of extra answer headers (a header flood, AC-15).
    /// </summary>
    public void Next(int status, string? location = null, TimeSpan? delay = null, int headerBytes = 0, byte[]? body = null,
        IReadOnlyList<(string Name, string Value)>? headers = null) =>
        _script.Enqueue(new Answer(status, location, delay ?? TimeSpan.Zero, headerBytes, body, headers));

    /// <summary>The most requests this receiver held open at once (spec 0058, AC-4).</summary>
    public int MostInFlight { get; private set; }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _loop;
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        _stop.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var head = new List<byte>();
            var one = new byte[1];
            while (!EndsWithBlankLine(head))
            {
                if (await stream.ReadAsync(one, _stop.Token) == 0)
                {
                    return;
                }

                head.Add(one[0]);
            }

            var lines = Encoding.ASCII.GetString([.. head]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var headers = lines.Skip(1).Select(l => (l[..l.IndexOf(':', StringComparison.Ordinal)], l[(l.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim())).ToList();
            var length = int.Parse(headers.FirstOrDefault(h => string.Equals(h.Item1, "content-length", StringComparison.OrdinalIgnoreCase)).Item2 ?? "0",
                System.Globalization.CultureInfo.InvariantCulture);
            var body = new byte[length];
            await stream.ReadExactlyAsync(body, _stop.Token);
            Requests.Enqueue(new ReceivedRequest(lines[0], headers, body));
            var open = Interlocked.Increment(ref _inFlight);
            lock (_script)
            {
                MostInFlight = Math.Max(MostInFlight, open);
            }

            var answer = _script.TryDequeue(out var scripted) ? scripted : new Answer(200, null, TimeSpan.Zero, 0, null, null);
            var (status, location, delay, headerBytes) = (answer.Status, answer.Location, answer.Delay, answer.HeaderBytes);
            try
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, _stop.Token);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }

            var flood = new StringBuilder();
            for (var i = 0; flood.Length < headerBytes; i++)
            {
                flood.Append(System.Globalization.CultureInfo.InvariantCulture, $"X-Flood-{i}: {new string('a', 1000)}\r\n");
            }

            foreach (var (name, value) in answer.Headers ?? [])
            {
                flood.Append(System.Globalization.CultureInfo.InvariantCulture, $"{name}: {value}\r\n");
            }

            var content = answer.Body ?? "ok"u8.ToArray();
            var top = $"HTTP/1.1 {status} X\r\nContent-Length: {content.Length}\r\nConnection: close\r\n{(location is null ? "" : $"Location: {location}\r\n")}{flood}\r\n";
            await stream.WriteAsync(Encoding.UTF8.GetBytes(top), _stop.Token);
            await stream.WriteAsync(content, _stop.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    private static bool EndsWithBlankLine(List<byte> bytes) =>
        bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n';
}
