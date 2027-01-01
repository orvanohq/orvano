using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Orvano.Sdk;

/// <summary>The waits, randomness and keys the transport uses; the tests replace them (spec 0073).</summary>
/// <param name="Delay">Waits between attempts.</param>
/// <param name="Jitter">A random number in [0, 1) for the retry wait.</param>
/// <param name="Key">16 random bytes for an idempotency key or a multipart boundary.</param>
internal sealed record TransportSeams(
    Func<TimeSpan, CancellationToken, Task> Delay,
    Func<double> Jitter,
    Func<byte[]> Key)
{
    public static readonly TransportSeams Default = new(
        Task.Delay,
        () => Random.Shared.NextDouble(),
        () => RandomNumberGenerator.GetBytes(16));
}

/// <summary>
/// Implements the seam over <see cref="HttpClient"/> (spec 0073, AC-6 to AC-8, the Dart core's rules of spec 0020):
/// builds each request, retries when that is safe, times each attempt out, and turns every failure into an
/// <see cref="OrvanoException"/>.
/// </summary>
internal sealed class HttpTransport : ITransport, IDisposable
{
    /// <summary>The longest <c>Retry-After</c> a call waits for before it gives up.</summary>
    private static readonly TimeSpan LongestRetryAfter = TimeSpan.FromSeconds(10);

    private static readonly HashSet<string> OwnHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Authorization", "Orvano-Project", "Idempotency-Key", "Orvano-Dry-Run",
    };

    private readonly string _secret;
    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly TimeSpan _timeout;
    private readonly int _maxAttempts;
    private readonly TransportSeams _seams;
    private int _disposed;

    public HttpTransport(string endpoint, string project, string secret, HttpClient? client, TimeSpan timeout, int maxAttempts, TransportSeams seams)
    {
        Endpoint = endpoint;
        Project = project;
        _secret = secret;
        _ownsClient = client is null;
        _client = client ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }, disposeHandler: true)
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        };
        _timeout = timeout;
        _maxAttempts = maxAttempts;
        _seams = seams;
    }

    /// <summary>The User-Agent: <c>orvano-csharp/&lt;version&gt;</c>.</summary>
    public static string UserAgent { get; } = "orvano-csharp/" + SdkVersion();

    /// <summary>The endpoint with no trailing <c>/</c>.</summary>
    public string Endpoint { get; }

    /// <summary>The project every project call names.</summary>
    public string Project { get; }

    public async Task<ApiAnswer> SendAsync(ApiCall call, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(call);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Validation.CheckPath(call.Path);
        foreach (var (name, value) in call.Headers)
        {
            Validation.CheckHeader(name, value);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // The server refuses a key with no Content-Length, and an upload of unknown length is sent once anyway.
        var key = call.Idempotent && !call.DryRun ? call.IdempotencyKey ?? (call.Form is { HasLength: false } ? null : Hex(_seams.Key())) : null;
        if (key is not null)
        {
            Validation.CheckHeader("Idempotency-Key", key);
        }

        var safe = call.Method == HttpMethod.Get || key is not null || call.DryRun;
        var once = call.Form is { IsReplayable: false };

        // A lost answer to a change that holds a secret shown once cannot be replayed, so such a change is retried only
        // after answers that prove it never ran (spec 0073, AC-7).
        var strict = call.SecretResponse && !call.DryRun;
        var attempts = 0;
        while (true)
        {
            attempts++;
            try
            {
                return await AttemptAsync(call, key, cancellationToken).ConfigureAwait(false);
            }
            catch (OrvanoException error) when (!once && safe && attempts < _maxAttempts && IsPassingFailure(error, strict))
            {
                var wait = RetryWait(error, attempts);
                if (wait is null)
                {
                    throw;
                }

                await _seams.Delay(wait.Value, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// A failure that may pass if tried again: no answer, a <c>503</c>, a <c>502</c> or <c>504</c> without a problem,
    /// a <c>429</c> <c>rate_limit.exceeded</c> or a <c>409</c> <c>idempotency.in_progress</c>. When
    /// <paramref name="strict"/>, only the answers that prove the call never ran: no answer, a timeout, a <c>502</c> or a
    /// <c>504</c> may hide a change that happened.
    /// </summary>
    public static bool IsPassingFailure(OrvanoException error, bool strict = false) => error switch
    {
        OrvanoNetworkException => !strict,
        OrvanoResponseException { Status: 503 } => true,
        OrvanoResponseException { Status: 502 or 504 } => !strict,
        OrvanoApiException api => api.Status == 503
            || (api.Status == 429 && api.Code == "rate_limit.exceeded")
            || (api.Status == 409 && api.Code == "idempotency.in_progress"),
        _ => false,
    };

    /// <summary><c>Retry-After</c> when the answer had one (null over 10 seconds: no retry), else equal jitter.</summary>
    private TimeSpan? RetryWait(OrvanoException error, int retry)
    {
        var retryAfter = error switch
        {
            OrvanoApiException api => api.RetryAfter,
            OrvanoResponseException plain => plain.RetryAfter,
            _ => null,
        };
        if (retryAfter is { } after)
        {
            return after > LongestRetryAfter ? null : after;
        }

        var ceiling = Math.Min(5000, 500 * Math.Pow(2, retry - 1));
        var half = ceiling / 2;
        return TimeSpan.FromMilliseconds(half + (_seams.Jitter() * half));
    }

    private async Task<ApiAnswer> AttemptAsync(ApiCall call, string? key, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        using var request = BuildRequest(call, key);
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            byte[] bytes;
            try
            {
                bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
            {
                // The status arrived, so a refusal keeps it whatever happened to its body (AC-8).
                if (!response.IsSuccessStatusCode)
                {
                    throw Failure(response, error);
                }

                if (error is OperationCanceledException)
                {
                    throw;
                }

                throw new OrvanoNetworkException("The answer broke off before its end.", error);
            }

            return Read(response, bytes);
        }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
        {
            // The caller's own token, not the per attempt one (AC-8).
            throw new OperationCanceledException(error.Message, error, cancellationToken);
        }
        catch (OperationCanceledException error)
        {
            throw new OrvanoNetworkException(isTimeout: true, error);
        }
        catch (HttpRequestException error)
        {
            throw new OrvanoNetworkException(isTimeout: false, error);
        }
        catch (IOException error)
        {
            throw new OrvanoNetworkException(isTimeout: false, error);
        }
    }

    private HttpRequestMessage BuildRequest(ApiCall call, string? key)
    {
        var request = new HttpRequestMessage(call.Method, Url(call));
        var headers = request.Headers;
        foreach (var (name, value) in call.Headers)
        {
            if (!OwnHeaders.Contains(name))
            {
                headers.TryAddWithoutValidation(name, value);
            }
        }

        headers.Accept.Add(new MediaTypeWithQualityHeaderValue(call.BinaryAnswer ? "*/*" : "application/json"));
        headers.TryAddWithoutValidation("User-Agent", UserAgent);
        if (call.ProjectScope != ProjectScope.None)
        {
            headers.TryAddWithoutValidation("Orvano-Project", Project);
        }

        if (call.Authenticated)
        {
            headers.Authorization = new AuthenticationHeaderValue("Bearer", _secret);
        }

        if (key is not null)
        {
            headers.TryAddWithoutValidation("Idempotency-Key", key);
        }

        if (call.DryRun)
        {
            headers.TryAddWithoutValidation("Orvano-Dry-Run", "true");
        }

        if (call.Form is { } form)
        {
            request.Content = FormContent(form);
        }
        else if (call.Body is { } body)
        {
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            request.Content = content;
        }

        return request;
    }

    private Uri Url(ApiCall call)
    {
        var text = new StringBuilder(Endpoint).Append(call.Path);
        var separator = '?';
        foreach (var (name, value) in call.Query)
        {
            text.Append(separator).Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
            separator = '&';
        }

        return new Uri(text.ToString(), UriKind.Absolute);
    }

    /// <summary>
    /// The form with a random boundary. Bytes give an exact <c>Content-Length</c>, which an idempotent upload needs; a
    /// stream of known length too.
    /// </summary>
    private MultipartFormDataContent FormContent(OrvanoForm form)
    {
        var content = new MultipartFormDataContent("orvano-" + Hex(_seams.Key()));
        foreach (var part in form.Parts)
        {
            HttpContent body;
            string? fileName = null;
            if (part.Upload is { } upload)
            {
                body = upload.Bytes is { } bytes ? new ByteArrayContent(bytes) : new UploadStreamContent(upload.Stream!, upload.Length);
                body.Headers.ContentType = MediaTypeHeaderValue.Parse(upload.ContentType);
                if (upload.Length is { } length)
                {
                    body.Headers.ContentLength = length;
                }

                fileName = upload.FileName;
            }
            else if (part.Json is { } json)
            {
                body = new ByteArrayContent(json);
                body.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            }
            else
            {
                body = new ByteArrayContent(Encoding.UTF8.GetBytes(part.Text!));
                body.Headers.ContentType = new MediaTypeHeaderValue("text/plain") { CharSet = "utf-8" };
            }

            var disposition = new ContentDispositionHeaderValue("form-data") { Name = Quote(part.Name) };
            if (fileName is not null)
            {
                // .NET takes no quote in filename, and the server reads filename* first.
                disposition.FileName = Quote(fileName.Replace('"', '_'));
                if (fileName.Contains('"', StringComparison.Ordinal))
                {
                    disposition.FileNameStar = fileName;
                }
            }

            body.Headers.ContentDisposition = disposition;
            content.Add(body);
        }

        return content;
    }

    /// <summary>
    /// The caller's stream as a body, never closed here (.NET's own <see cref="StreamContent"/> closes it). Its length is
    /// what is left of a stream that can seek, else the one the caller gave.
    /// </summary>
    private sealed class UploadStreamContent(Stream stream, long? length) : HttpContent
    {
        private readonly long _start = stream.CanSeek ? stream.Position : 0;
        private readonly long? _length = stream.CanSeek ? stream.Length - stream.Position : length;
        private bool _sent;

        protected override bool TryComputeLength(out long length)
        {
            length = _length ?? 0;
            return _length is not null;
        }

        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) =>
            SerializeToStreamAsync(target, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream target, TransportContext? context, CancellationToken cancellationToken)
        {
            // Only a redirect the caller's own HttpClient follows sends one request's body twice.
            if (_sent && !stream.CanSeek)
            {
                throw new InvalidOperationException("The upload's stream was already sent and cannot be read again.");
            }

            _sent = true;
            if (stream.CanSeek)
            {
                stream.Position = _start;
            }

            await stream.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string Quote(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>The answer, or the exception it means (AC-8).</summary>
    private static ApiAnswer Read(HttpResponseMessage response, byte[] bytes)
    {
        var status = (int)response.StatusCode;
        var requestId = Header(response, "Orvano-Request-Id");
        if (status is >= 200 and < 300)
        {
            return new ApiAnswer(status, status is 202 or 204 ? [] : bytes, requestId);
        }

        var retryAfter = ReadRetryAfter(Header(response, "Retry-After"));
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (status >= 400 && string.Equals(mediaType, "application/problem+json", StringComparison.OrdinalIgnoreCase)
            && ReadProblem(status, bytes, requestId, retryAfter) is { } problem)
        {
            throw problem;
        }

        throw Failure(response);
    }

    /// <summary>A failure answer with no problem in it.</summary>
    private static OrvanoResponseException Failure(HttpResponseMessage response, Exception? error = null) =>
        new((int)response.StatusCode, Header(response, "Orvano-Request-Id"), error) { RetryAfter = ReadRetryAfter(Header(response, "Retry-After")) };

    private static OrvanoApiException? ReadProblem(int status, byte[] bytes, string? requestId, TimeSpan? retryAfter)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "code") is not { } code)
            {
                return null;
            }

            var fields = new List<OrvanoFieldError>();
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in errors.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object)
                    {
                        fields.Add(new OrvanoFieldError(Text(item, "in") ?? "", Text(item, "field") ?? "", Text(item, "code") ?? "", Text(item, "detail") ?? ""));
                    }
                }
            }

            return new OrvanoApiException(status, code, Text(root, "title"), Text(root, "detail"), Text(root, "hint"),
                Text(root, "docs_url"), Text(root, "request_id") ?? requestId, fields, retryAfter);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    /// <summary><c>Retry-After</c> as whole seconds from 0 to 2,147,483,647; anything else is absent.</summary>
    internal static TimeSpan? ReadRetryAfter(string? value)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 10 || !trimmed.All(char.IsAsciiDigit))
        {
            return null;
        }

        var seconds = long.Parse(trimmed, CultureInfo.InvariantCulture);
        return seconds > int.MaxValue ? null : TimeSpan.FromSeconds(seconds);
    }

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);

    private static string SdkVersion()
    {
        var version = typeof(HttpTransport).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? version : version[..plus];
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _ownsClient)
        {
            _client.Dispose();
        }
    }
}
