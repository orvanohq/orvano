using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Orvano.Cli.Core;

/// <summary>How one call is sent (spec 0031, AC-18).</summary>
internal sealed record CallOptions
{
    /// <summary>The project, sent as <c>Orvano-Project</c>.</summary>
    public string? Project { get; init; }

    /// <summary>A change that sends a fresh <c>Idempotency-Key</c>, reused by its retries. Off for the start, the exchange and the precheck.</summary>
    public bool Idempotent { get; init; } = true;

    /// <summary>Sends <c>Orvano-Dry-Run: true</c>: the answer is the dry run envelope.</summary>
    public bool DryRun { get; init; }

    /// <summary>Whether the call may be retried (a <c>GET</c>, a change with its key, the start). Never the exchange.</summary>
    public bool Retry { get; init; } = true;

    /// <summary>How long the call may take (30 seconds; an apply 660).</summary>
    public TimeSpan Timeout { get; init; } = ApiClient.DefaultTimeout;

    /// <summary>Whether to send the token. Off for the anonymous setup read, start and exchange.</summary>
    public bool Authenticated { get; init; } = true;

    /// <summary>More request headers, sent as they are (spec 0059's seed: <c>Cookie</c>, <c>Orvano-Csrf</c>, <c>Origin</c>).</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; init; } = [];

    /// <summary>Called with the answer's headers on success (spec 0059's seed reads <c>Set-Cookie</c>).</summary>
    public Action<HttpResponseHeaders>? OnHeaders { get; init; }
}

/// <summary>A raw answer (spec 0070): the status, the headers (names without case), the body text, and the problem when the call failed.</summary>
internal sealed record RawAnswer(int Status, IReadOnlyDictionary<string, string> Headers, string Text, CliException? Problem)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>
/// Thrown when a call could not be sent at all because the connection was refused: nothing reached the server, so
/// the device flow's poll loop may try again (AC-18).
/// </summary>
internal sealed class NotSentException(CliException inner) : Exception(inner.Message, inner)
{
    public CliException Error { get; } = inner;
}

/// <summary>
/// The one HTTP client of a run: the <c>User-Agent</c>, the bearer token, <c>Orvano-Project</c>, an
/// <c>Idempotency-Key</c> per change, <c>Orvano-Dry-Run</c>, the retries and the timeouts of spec 0031, AC-18. A
/// problem answer becomes a <see cref="CliException"/> with the API's code; an answer that is not JSON or not the
/// expected shape becomes <c>cli.unexpected</c>.
/// </summary>
internal sealed class ApiClient : IDisposable
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ApplyTimeout = TimeSpan.FromSeconds(660);
    public const int MaxRetryAfterSeconds = 30;

    private static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    private readonly CliHost _host;
    private readonly HttpClient _http;
    private readonly string? _token;

    /// <param name="host">The machine the CLI runs on.</param>
    /// <param name="baseUrl">The instance, with no trailing slash.</param>
    /// <param name="token">The bearer token, or none.</param>
    /// <param name="handler">Another handler than <see cref="CliHost.Handler"/> (spec 0089: the container address, no proxy).</param>
    public ApiClient(CliHost host, string baseUrl, string? token, HttpMessageHandler? handler = null)
    {
        _host = host;
        _token = token;
        BaseUrl = baseUrl;
        _http = new HttpClient(handler ?? host.Handler, disposeHandler: false) { BaseAddress = new Uri(baseUrl + "/"), Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }

    public string BaseUrl { get; }

    public Task<T> GetAsync<T>(string path, JsonTypeInfo<T> response, CancellationToken cancellationToken, CallOptions? options = null) =>
        SendAsync<object, T>(HttpMethod.Get, path, null, null, response, options ?? new CallOptions(), cancellationToken);

    public Task<T> PostAsync<TRequest, T>(string path, TRequest body, JsonTypeInfo<TRequest> request, JsonTypeInfo<T> response, CallOptions options, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Post, path, body, request, response, options, cancellationToken);

    /// <summary>Sends any method with an optional body, answering the JSON read as <typeparamref name="T"/> (<c>default</c> for a <c>204</c> when <paramref name="response"/> is null).</summary>
    public Task<T> CallAsync<TRequest, T>(HttpMethod method, string path, TRequest? body, JsonTypeInfo<TRequest>? request, JsonTypeInfo<T>? response, CallOptions options,
        CancellationToken cancellationToken) =>
        SendAsync(method, path, body, request, response, options, cancellationToken);

    /// <summary>
    /// Sends a body that is not JSON, such as a multipart upload (spec 0055). <paramref name="content"/> builds the body
    /// again for each attempt, so a retry never sends a stream that was already read.
    /// </summary>
    public Task<T> SendContentAsync<T>(HttpMethod method, string path, Func<HttpContent> content, JsonTypeInfo<T> response, CallOptions options,
        CancellationToken cancellationToken) =>
        SendAsync<object, T>(method, path, null, null, response, options, cancellationToken, content);

    /// <summary>The dry run form of <see cref="SendContentAsync"/>: the envelope's <c>result</c> read as <typeparamref name="T"/>.</summary>
    public Task<T?> DryRunContentAsync<T>(HttpMethod method, string path, Func<HttpContent> content, JsonTypeInfo<T> result, CallOptions options,
        CancellationToken cancellationToken)
        where T : class =>
        DryRunAsync<object, T>(method, path, null, null, result, options, cancellationToken, content);

    public Task DeleteAsync(string path, CallOptions options, CancellationToken cancellationToken) =>
        SendAsync<object, NoContent>(HttpMethod.Delete, path, null, null, null, options, cancellationToken);

    /// <summary>Sends with <c>Orvano-Dry-Run</c> and answers the envelope's <c>result</c> read as <typeparamref name="T"/>.</summary>
    public async Task<T?> DryRunAsync<TRequest, T>(HttpMethod method, string path, TRequest? body, JsonTypeInfo<TRequest>? request, JsonTypeInfo<T> result, CallOptions options, CancellationToken cancellationToken,
        Func<HttpContent>? content = null)
        where T : class
    {
        var envelope = await SendAsync(method, path, body, request, CliJsonContext.Default.DryRunEnvelope, options with { DryRun = true }, cancellationToken, content).ConfigureAwait(false);
        if (envelope.Result is not { ValueKind: JsonValueKind.Object } value)
        {
            return null;
        }

        try
        {
            return value.Deserialize(result);
        }
        catch (JsonException)
        {
            throw CliErrors.Unexpected($"The dry run answer from {BaseUrl} is not the shape this CLI expects.", envelope.Status);
        }
    }

    /// <summary>
    /// Sends any method with an optional body built again for each attempt, and answers the status, the headers and
    /// the body text (spec 0070: the generated commands and the tus upload). A problem answer throws as usual, unless
    /// <paramref name="problems"/> is set: then it is answered too, with <see cref="RawAnswer.Problem"/> set and its
    /// headers kept (the tus offset of a <c>409</c>).
    /// </summary>
    public Task<RawAnswer> RawAsync(HttpMethod method, string path, Func<HttpContent>? content, CallOptions options, CancellationToken cancellationToken,
        bool problems = false) =>
        SendCoreAsync(method, path, content, options,
            (answer, text) => new RawAnswer((int)answer.StatusCode, Headers(answer), text, null),
            problems ? (answer, problem) => new RawAnswer((int)answer.StatusCode, Headers(answer), "", problem) : null,
            cancellationToken);

    /// <summary>
    /// Downloads a body that is not JSON (spec 0070, <c>storage cp</c>): <paramref name="consume"/> reads the stream,
    /// which fails after <paramref name="idle"/> with no bytes. Sends <c>Accept: */*</c> and is never retried once the
    /// body started.
    /// </summary>
    public async Task DownloadAsync(string path, CallOptions options, TimeSpan idle, Func<Stream, CancellationToken, Task> consume, CancellationToken cancellationToken)
    {
        using var message = Message(HttpMethod.Get, path, options, null);
        message.Headers.Accept.Clear();
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        HttpResponseMessage answer;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(options.Timeout);
            try
            {
                answer = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw CliErrors.Timeout(BaseUrl);
            }
            catch (HttpRequestException)
            {
                throw CliErrors.Network(BaseUrl);
            }
        }

        using (answer)
        {
            if (!answer.IsSuccessStatusCode)
            {
                using var read = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                read.CancelAfter(options.Timeout);
                throw Problem(answer, await ReadAsync(answer, read.Token, cancellationToken).ConfigureAwait(false));
            }

            using var watch = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await using var body = await answer.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var guarded = new IdleStream(body, idle, watch);
            try
            {
                await consume(guarded, watch.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw CliErrors.Timeout(BaseUrl, "The download stopped sending bytes. Try again.");
            }
            catch (HttpRequestException)
            {
                throw CliErrors.Network(BaseUrl, "The download broke off. Try again.");
            }
            catch (IOException e) when (e.InnerException is HttpRequestException)
            {
                throw CliErrors.Network(BaseUrl, "The download broke off. Try again.");
            }
        }
    }

    private Task<T> SendAsync<TRequest, T>(
        HttpMethod method,
        string path,
        TRequest? body,
        JsonTypeInfo<TRequest>? request,
        JsonTypeInfo<T>? response,
        CallOptions options,
        CancellationToken cancellationToken,
        Func<HttpContent>? content = null)
    {
        content ??= body is not null && request is not null ? () => JsonContent.Create(body, request) : null;
        return SendCoreAsync(method, path, content, options, (answer, text) => Decode(answer, text, response), null, cancellationToken);
    }

    /// <summary>
    /// Refuses a path one of whose parts is empty, <c>.</c> or <c>..</c>: a URL drops such a part, so the call would reach
    /// another operation than the one the command names. Every argument is escaped, so only these values get here.
    /// </summary>
    private static void CheckPath(string path)
    {
        var end = path.IndexOf('?', StringComparison.Ordinal);
        foreach (var part in (end < 0 ? path : path[..end]).TrimStart('/').Split('/'))
        {
            if (part is "" or "." or "..")
            {
                throw CliErrors.Usage("An ID or a name cannot be empty, \".\" or \"..\".");
            }
        }
    }

    /// <summary>
    /// Adds a header, and refuses a value that holds anything but printable ASCII, so a value is exactly one header. A
    /// project may come from a flag, a variable or the link file, and a header from an earlier answer.
    /// </summary>
    private static void AddHeader(HttpRequestMessage message, string name, string value)
    {
        if (value.Any(c => c is < ' ' or > '~'))
        {
            throw CliErrors.Usage($"The value for the {name} header can hold only printable ASCII characters.");
        }

        message.Headers.TryAddWithoutValidation(name, value);
    }

    private HttpRequestMessage Message(HttpMethod method, string path, CallOptions options, string? key)
    {
        CheckPath(path);
        var message = new HttpRequestMessage(method, path.TrimStart('/'));
        message.Headers.TryAddWithoutValidation("User-Agent", _host.UserAgent);
        message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (options.Authenticated && _token is not null)
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        }

        if (options.Project is not null)
        {
            AddHeader(message, "Orvano-Project", options.Project);
        }

        if (key is not null)
        {
            message.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        if (options.DryRun)
        {
            message.Headers.TryAddWithoutValidation("Orvano-Dry-Run", "true");
        }

        foreach (var (name, value) in options.Headers)
        {
            AddHeader(message, name, value);
        }

        return message;
    }

    private async Task<T> SendCoreAsync<T>(
        HttpMethod method,
        string path,
        Func<HttpContent>? content,
        CallOptions options,
        Func<HttpResponseMessage, string, T> success,
        Func<HttpResponseMessage, CliException, T>? failure,
        CancellationToken cancellationToken)
    {
        var change = method != HttpMethod.Get && method != HttpMethod.Head;
        var key = change && options.Idempotent ? _host.NewIdempotencyKey() : null;
        var attempts = options.Retry ? 1 + Backoff.Length : 1;
        for (var attempt = 0; ; attempt++)
        {
            using var message = Message(method, path, options, key);
            if (content is not null)
            {
                message.Content = content();
            }

            var last = attempt + 1 >= attempts;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.Timeout);
            HttpResponseMessage answer;
            try
            {
                answer = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw CliErrors.Timeout(BaseUrl, options.Retry ? null : "Run orvano login again: the sign in may have finished on the server.");
            }
            catch (HttpRequestException e)
            {
                var refused = e.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError;
                if (!last && refused)
                {
                    await _host.Delay(Backoff[attempt], cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var error = CliErrors.Network(BaseUrl, options.Retry || refused ? null : "Run orvano login again: the sign in may have finished on the server.");
                throw refused ? new NotSentException(error) : error;
            }

            using (answer)
            {
                var text = await ReadAsync(answer, timeout.Token, cancellationToken).ConfigureAwait(false);
                if (answer.IsSuccessStatusCode)
                {
                    options.OnHeaders?.Invoke(answer.Headers);
                    return success(answer, text);
                }

                var problem = Problem(answer, text);
                if (!last && Retryable(answer.StatusCode, problem))
                {
                    var wait = problem.RetryAfter is { } seconds ? TimeSpan.FromSeconds(seconds) : Backoff[attempt];
                    await _host.Delay(wait, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return failure is not null ? failure(answer, problem) : throw problem;
            }
        }
    }

    private async Task<string> ReadAsync(HttpResponseMessage answer, CancellationToken timeout, CancellationToken cancellationToken)
    {
        try
        {
            return await answer.Content.ReadAsStringAsync(timeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw CliErrors.Timeout(BaseUrl);
        }
        catch (HttpRequestException)
        {
            throw CliErrors.Network(BaseUrl);
        }
    }

    // A GET or a change with its key: no connection, 502, 503, 504, and 429 or 409 db.apply_in_progress whose
    // Retry-After is at most 30 seconds.
    private static bool Retryable(HttpStatusCode status, CliException problem) => (int)status switch
    {
        502 or 503 or 504 => true,
        429 => problem.RetryAfter is null or <= MaxRetryAfterSeconds,
        409 => problem.Code == "db.apply_in_progress" && problem.RetryAfter is null or <= MaxRetryAfterSeconds,
        _ => false,
    };

    private T Decode<T>(HttpResponseMessage answer, string text, JsonTypeInfo<T>? response)
    {
        if (response is null)
        {
            return default!;
        }

        if (typeof(T) == typeof(NoContent))
        {
            return (T)(object)NoContent.Value;
        }

        try
        {
            return JsonSerializer.Deserialize(text, response) ?? throw new JsonException("null");
        }
        catch (JsonException)
        {
            throw CliErrors.Unexpected($"The answer from {BaseUrl} is not the shape this CLI expects (HTTP {(int)answer.StatusCode}).", (int)answer.StatusCode, RequestId(answer));
        }
    }

    private CliException Problem(HttpResponseMessage answer, string text)
    {
        var status = (int)answer.StatusCode;
        var retryAfter = RetryAfterSeconds(answer);
        ApiProblem? problem = null;
        try
        {
            problem = text.Length > 0 ? JsonSerializer.Deserialize(text, CliJsonContext.Default.ApiProblem) : null;
        }
        catch (JsonException)
        {
        }

        if (problem?.Code is not { Length: > 0 } code)
        {
            return (int)answer.StatusCode is 502 or 503 or 504 or 429
                ? new CliException("cli.network", $"{BaseUrl} answered HTTP {status}.", "Try again in a moment.", ExitCodes.Unavailable, status, RequestId(answer), retryAfter: retryAfter)
                : CliErrors.Unexpected($"{BaseUrl} answered HTTP {status} without an Orvano problem body.", status, RequestId(answer));
        }

        var errors = (problem.Errors ?? []).Select(e => new CliFieldError(e.Field ?? "", e.Code ?? "", e.Detail ?? "")).ToList();
        return new CliException(code, problem.Detail ?? problem.Title ?? code, problem.Hint, ExitCodes.ForProblem(status, code), status,
            problem.RequestId ?? RequestId(answer), problem.DocsUrl, problem.Title, errors, retryAfter);
    }

    private static int? RetryAfterSeconds(HttpResponseMessage answer) =>
        answer.Headers.TryGetValues("Retry-After", out var values)
        && int.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? seconds
            : null;

    /// <summary>The answer's headers and content headers, names compared without case.</summary>
    private static Dictionary<string, string> Headers(HttpResponseMessage answer)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in answer.Headers.Concat(answer.Content.Headers))
        {
            headers[name] = string.Join(", ", values);
        }

        return headers;
    }

    private static string? RequestId(HttpResponseMessage answer) =>
        answer.Headers.TryGetValues("Orvano-Request-Id", out var values) ? values.FirstOrDefault() : null;

    public void Dispose() => _http.Dispose();
}
