using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Orvano.Sdk.Tests.Support;

/// <summary>One request the fake saw, read before the SDK disposed it.</summary>
internal sealed record SeenRequest(HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, string? ContentType, long? ContentLength, byte[] Body)
{
    public string Text => Encoding.UTF8.GetString(Body);

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>A fake <see cref="HttpMessageHandler"/>: answers from a queue and records every request.</summary>
internal sealed class FakeHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _answers = new();

    public List<SeenRequest> Seen { get; } = [];

    public FakeHandler Json(int status, string json, params (string Name, string Value)[] headers) =>
        Then((_, _) => Task.FromResult(Response(status, json, "application/json", headers)));

    public FakeHandler Problem(int status, string code, params (string Name, string Value)[] headers) =>
        Then((_, _) => Task.FromResult(Response(status,
            $$"""{"type":"about:blank","title":"Refused","status":{{status}},"detail":"No.","code":"{{code}}","hint":"Try again.","request_id":"req_1"}""",
            "application/problem+json", headers)));

    public FakeHandler Plain(int status, string text = "", params (string Name, string Value)[] headers) =>
        Then((_, _) => Task.FromResult(Response(status, text, "text/plain", headers)));

    public FakeHandler Bytes(int status, byte[] bytes) =>
        Then((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(bytes) }));

    public FakeHandler Empty(int status) =>
        Then((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent([]) }));

    public FakeHandler Drop() => Then((_, _) => throw new HttpRequestException("connection reset"));

    /// <summary>An answer whose status and headers arrive and whose body breaks off.</summary>
    public FakeHandler Cut(int status, params (string Name, string Value)[] headers) => Then((_, _) =>
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StreamContent(new BrokenStream()) };
        foreach (var (name, value) in headers)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }

        return Task.FromResult(response);
    });

    public FakeHandler Hang() => Then(async (_, token) =>
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        throw new InvalidOperationException("unreachable");
    });

    public FakeHandler Then(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer)
    {
        _answers.Enqueue(answer);
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase);
        var length = request.Content?.Headers.ContentLength;
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        Seen.Add(new SeenRequest(request.Method, request.RequestUri!, headers, request.Content?.Headers.ContentType?.ToString(), length, body));
        if (_answers.Count == 0)
        {
            throw new InvalidOperationException($"No answer queued for {request.Method} {request.RequestUri}.");
        }

        return await _answers.Dequeue()(request, cancellationToken);
    }

    private static HttpResponseMessage Response(int status, string body, string type, (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(body, Encoding.UTF8, new MediaTypeHeaderValue(type)),
        };
        foreach (var (name, value) in headers)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }

        return response;
    }
}

/// <summary>A stream that cannot tell its length, like a request body or a network stream.</summary>
internal class ForwardStream(byte[] bytes) : MemoryStream(bytes)
{
    public override bool CanSeek => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }
}

/// <summary>A stream whose connection breaks at the first read.</summary>
internal sealed class BrokenStream() : ForwardStream([])
{
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("connection reset");

    public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) => throw new IOException("connection reset");
}

/// <summary>A stream that never sends a byte.</summary>
internal sealed class SilentStream() : ForwardStream([])
{
    public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) => await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
}

/// <summary>Builds clients over a <see cref="FakeHandler"/> with no real waits and fixed keys.</summary>
internal static class Fakes
{
    public const string Url = "https://orvano.example.com";
    public const string Project = "prj_01hqz3v9k8m4n6p2r5s7t9w1x3";
    public const string ApiKey = "ork_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef";
    public const string AgentToken = "ora_0123456789abcdefghjkmnpqrstvwxyz0123456789abcdef";

    public static List<TimeSpan> Waits { get; } = [];

    public static TransportSeams Seams(List<TimeSpan>? waits = null, double jitter = 0.5) => new(
        (wait, _) =>
        {
            (waits ?? []).Add(wait);
            return Task.CompletedTask;
        },
        () => jitter,
        () => Enumerable.Range(0, 16).Select(i => (byte)i).ToArray());

    public static OrvanoServerOptions Options(HttpMessageHandler handler, int maxAttempts = 3) => new()
    {
        Url = new Uri(Url),
        Project = Project,
        ApiKey = ApiKey,
        HttpClient = new HttpClient(handler),
        MaxAttempts = maxAttempts,
    };

    public static OrvanoServer Server(FakeHandler handler, List<TimeSpan>? waits = null, int maxAttempts = 3) =>
        OrvanoServer.Create(Options(handler, maxAttempts), Seams(waits));

    public static FixtureServer Fixture(FakeHandler handler, List<TimeSpan>? waits = null, int maxAttempts = 3, TimeSpan? timeout = null) =>
        new(new HttpTransport(Url, Project, ApiKey, new HttpClient(handler), timeout ?? TimeSpan.FromSeconds(30), maxAttempts, Seams(waits)));
}

/// <summary>The fixture contract's services over a real transport.</summary>
internal sealed class FixtureServer(ITransport transport) : Fixture.ServerServices(transport);
