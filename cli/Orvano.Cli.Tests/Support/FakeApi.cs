using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Orvano.Cli.Tests.Support;

/// <summary>One request the CLI sent, as the fake API saw it.</summary>
internal sealed record Sent(HttpMethod Method, string Path, IReadOnlyDictionary<string, string> Headers, string? Body)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    public JsonNode? Json => Body is null ? null : JsonNode.Parse(Body);
}

/// <summary>
/// A scripted Orvano API: each route answers from its queue (the last answer repeats), every request is recorded, and
/// an unscripted request fails the test.
/// </summary>
internal sealed class FakeApi : HttpMessageHandler
{
    private readonly Dictionary<string, Queue<Func<Sent, HttpResponseMessage>>> _routes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<Sent, HttpResponseMessage>> _last = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>Awaited before each answer (spec 0072's relay tests hold a request open with it).</summary>
    public Func<Sent, CancellationToken, Task>? Before { get; set; }

    public List<Sent> Requests { get; } = [];

    /// <summary>The first thing wrong with the script: a request it has no answer for. <see cref="TestCli.RunAsync"/> fails on it.</summary>
    public string? Unscripted { get; private set; }

    /// <summary>Requests to this method and path (query included).</summary>
    public IReadOnlyList<Sent> To(HttpMethod method, string path)
    {
        lock (_lock)
        {
            return [.. Requests.Where(r => r.Method == method && r.Path == path)];
        }
    }

    public FakeApi On(HttpMethod method, string path, params Func<Sent, HttpResponseMessage>[] answers)
    {
        using var held = _lock.EnterScope();
        var key = Key(method, path);
        if (!_routes.TryGetValue(key, out var queue))
        {
            queue = new Queue<Func<Sent, HttpResponseMessage>>();
            _routes[key] = queue;
        }

        foreach (var answer in answers)
        {
            queue.Enqueue(answer);
        }

        return this;
    }

    public FakeApi On(HttpMethod method, string path, int status, string json) => On(method, path, _ => Json(status, json));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        headers["User-Agent"] = request.Headers.UserAgent.ToString();
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var sent = new Sent(request.Method, request.RequestUri!.PathAndQuery, headers, body);
        Func<Sent, HttpResponseMessage>? answer;
        var key = Key(request.Method, sent.Path);
        lock (_lock)
        {
            Requests.Add(sent);
            if (_routes.TryGetValue(key, out var queue) && queue.TryDequeue(out answer))
            {
                _last[key] = answer;
            }
            else if (!_last.TryGetValue(key, out answer))
            {
                Unscripted = $"The fake API has no answer for {request.Method} {sent.Path}.";
                throw new InvalidOperationException(Unscripted);
            }
        }

        if (Before is { } before)
        {
            await before(sent, cancellationToken);
        }

        var response = answer(sent);
        response.RequestMessage = request;
        return response;
    }

    private static string Key(HttpMethod method, string path) => $"{method} {path}";

    public static HttpResponseMessage Json(int status, string json, params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }

        return response;
    }

    public static HttpResponseMessage Empty(int status, params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent([]) };
        foreach (var (name, value) in headers)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }

        return response;
    }

    /// <summary>A body of bytes, such as a file download.</summary>
    public static HttpResponseMessage Bytes(byte[] bytes, string type = "application/octet-stream")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
        return response;
    }

    public static HttpResponseMessage Problem(int status, string code, string detail = "Something is wrong.", string? hint = "Do the right thing.", int? retryAfter = null, string? errors = null)
    {
        var json = new JsonObject
        {
            ["type"] = $"https://orvano.dev/errors/{code}",
            ["title"] = code,
            ["status"] = status,
            ["code"] = code,
            ["detail"] = detail,
            ["hint"] = hint,
            ["request_id"] = "req_test",
        };
        if (errors is not null)
        {
            json["errors"] = JsonNode.Parse(errors);
        }

        return retryAfter is { } seconds
            ? Json(status, json.ToJsonString(), ("Retry-After", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            : Json(status, json.ToJsonString());
    }

    /// <summary>A connection that was refused before anything was sent.</summary>
    public static Func<Sent, HttpResponseMessage> Refused => _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused");

    /// <summary>A connection that broke after the request went out.</summary>
    public static Func<Sent, HttpResponseMessage> Broken => _ => throw new HttpRequestException(HttpRequestError.ResponseEnded, "ended");
}
