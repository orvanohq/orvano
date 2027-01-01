using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Reflection;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Outbound;
using Orvano.Wire.Json;

namespace Orvano.Modules.GitHub.Client;

/// <summary>How a request to GitHub proves who sends it. Its text never reaches a log.</summary>
internal sealed class GitHubAuth
{
    private GitHubAuth(string value, bool isJwt)
    {
        Value = value;
        IsJwt = isJwt;
    }

    /// <summary>The bearer value.</summary>
    public string Value { get; }

    /// <summary>Whether it is the App's JWT rather than an installation token.</summary>
    public bool IsJwt { get; }

    public static GitHubAuth Jwt(string jwt) => new(jwt, true);

    public static GitHubAuth Token(string token) => new(token, false);

    /// <summary>Leaves the value out.</summary>
    public override string ToString() => IsJwt ? "GitHubAuth(jwt)" : "GitHubAuth(token)";
}

/// <summary>One answer from GitHub: its status, its JSON (or null) and the headers the failure mapping reads.</summary>
internal sealed record GitHubReply(int Status, JsonElement? Json, string? Text, string? RetryAfter, string? RateLimitRemaining, string? RateLimitReset, Uri? Location)
{
    public bool IsSuccess => Status is >= 200 and < 300;
}

/// <summary>
/// Every request to GitHub (spec 0066, AC-11): one <see cref="HttpClient"/> over a <see cref="SocketsHttpHandler"/> whose
/// connect step is <see cref="GuardedConnector"/>. HTTP/1.1, no proxy, no automatic redirect, no cookies, no trace
/// headers, TLS 1.2 or 1.3. It reaches only the host of <c>GitHub:ApiUrl</c> and, for an archive's one redirect,
/// <c>GitHub:CodeloadHost</c>. Each request is marked untraced, so no span records a path; a log line names the
/// operation, the status and <c>x-github-request-id</c>, never a token, JWT, code, URL or body.
/// </summary>
internal sealed partial class GitHubClient : IDisposable
{
    /// <summary>The most bytes of a JSON answer read.</summary>
    public const int MaxJsonBytes = 1024 * 1024;

    /// <summary>The API version every request names.</summary>
    public const string ApiVersion = "2022-11-28";

    private readonly HttpClient _client;
    private readonly GitHubOptions _options;
    private readonly Uri _api;
    private readonly CodeloadTarget _codeload;
    private readonly GitHubMetrics _metrics;
    private readonly ILogger<GitHubClient> _logger;

    public GitHubClient(IOptions<GitHubOptions> options, IOutboundDns dns, OwnAddresses own, GitHubMetrics metrics, ILogger<GitHubClient> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _metrics = metrics;
        _logger = logger;
        _api = new Uri(_options.ApiBase + "/", UriKind.Absolute);
        if (!CodeloadTarget.TryParse(_options.CodeloadHost, out _codeload))
        {
            throw new InvalidOperationException("The setting GitHub:CodeloadHost is not a host name.");
        }

        // GitHub:AllowLocal (tests, a developer's machine) lifts the ranges so a stub on a local address answers.
        var rule = _options.AllowLocal
            ? new OutboundAddressRule([IPNetwork.Parse("0.0.0.0/0"), IPNetwork.Parse("::/0")])
            : OutboundAddressRule.Strict;
        var connector = new GuardedConnector(rule, dns, _options.AllowLocal ? null : own);
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = connector.ConnectAsync,
            UseProxy = false,
            AllowAutoRedirect = false,
            ActivityHeadersPropagator = null,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxResponseHeadersLength = 64,
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            SslOptions = new SslClientAuthenticationOptions { EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 },
        };
        _client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
    }

    /// <summary>The <c>User-Agent</c>: <c>Orvano/</c> and the informational version up to any <c>+</c>.</summary>
    public static string UserAgent { get; } = "Orvano/" + VersionText();

    /// <summary>
    /// Sends one request to the API with <paramref name="path"/> relative to <c>GitHub:ApiUrl</c>, reading at most
    /// <see cref="MaxJsonBytes"/> of a JSON answer. Throws <see cref="GitHubSourceException"/> (unavailable) only when no
    /// answer came: a timeout, a refused or failed connection, an oversized or unreadable body.
    /// </summary>
    public async Task<GitHubReply> SendAsync(string operation, HttpMethod method, string path, GitHubAuth? auth, string? jsonBody, CancellationToken cancellationToken,
        string? accept = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var request = NewRequest(method, new Uri(_api, path.TrimStart('/')), accept ?? "application/vnd.github+json");
        if (auth is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.Value);
        }

        if (jsonBody is not null)
        {
            request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.RequestTimeout);
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var answer = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            var reply = await ReadReplyAsync(answer, deadline.Token).ConfigureAwait(false);
            Record(operation, reply.Status, answer, started);
            return reply;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Failed(operation, "timed out", started);
        }
        catch (HttpRequestException exception)
        {
            throw Failed(operation, exception.InnerException is OutboundRefusedException ? "refused by the outbound guard" : "could not connect", started);
        }
        catch (IOException)
        {
            throw Failed(operation, "broke off", started);
        }
    }

    /// <summary>
    /// Downloads an archive: <paramref name="path"/> must answer <c>302</c> to <c>GitHub:CodeloadHost</c>, which is
    /// followed once without <c>Authorization</c>; its body is copied into <paramref name="output"/>, stopping with
    /// <see cref="GitHubSourceFailure.TooLarge"/> past <paramref name="maxBytes"/>. Answers the bytes written. Every
    /// other answer is mapped as <see cref="GitHubFailures.For"/> does.
    /// </summary>
    public async Task<long> DownloadAsync(string operation, string path, GitHubAuth auth, Stream output, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(output);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_options.ArchiveTimeout);
        var started = Stopwatch.GetTimestamp();
        try
        {
            Uri location;
            using (var first = NewRequest(HttpMethod.Get, new Uri(_api, path.TrimStart('/')), "application/vnd.github+json"))
            {
                first.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.Value);
                using var answer = await _client.SendAsync(first, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                var status = (int)answer.StatusCode;
                if (status != 302)
                {
                    var reply = await ReadReplyAsync(answer, deadline.Token).ConfigureAwait(false);
                    Record(operation, status, answer, started);
                    throw GitHubFailures.For(operation, reply, auth, repositoryEndpoint: true);
                }

                if (answer.Headers.Location is not { IsAbsoluteUri: true } target || !_codeload.Matches(target, _options.AllowLocal))
                {
                    Record(operation, status, answer, started);
                    throw new GitHubSourceException(GitHubSourceFailure.Unavailable, "GitHub redirected the archive somewhere other than its download host.");
                }

                location = target;
            }

            // The one redirect followed: no Authorization, the guard runs again on the new host.
            using var second = NewRequest(HttpMethod.Get, location, "*/*");
            using var download = await _client.SendAsync(second, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            var downloadStatus = (int)download.StatusCode;
            if (downloadStatus != 200)
            {
                var reply = await ReadReplyAsync(download, deadline.Token).ConfigureAwait(false);
                Record(operation, downloadStatus, download, started);
                throw GitHubFailures.For(operation, reply with { Location = null }, auth, repositoryEndpoint: false);
            }

            if (download.Content.Headers.ContentLength is { } declared && declared > maxBytes)
            {
                Record(operation, downloadStatus, download, started);
                throw TooLarge(maxBytes);
            }

            var written = 0L;
            var buffer = new byte[81_920];
            await using (var body = await download.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false))
            {
                int read;
                while ((read = await body.ReadAsync(buffer, deadline.Token).ConfigureAwait(false)) > 0)
                {
                    written += read;
                    if (written > maxBytes)
                    {
                        Record(operation, downloadStatus, download, started);
                        throw TooLarge(maxBytes);
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), deadline.Token).ConfigureAwait(false);
                }
            }

            Record(operation, downloadStatus, download, started);
            return written;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw Failed(operation, "timed out", started);
        }
        catch (HttpRequestException exception)
        {
            throw Failed(operation, exception.InnerException is OutboundRefusedException ? "refused by the outbound guard" : "could not connect", started);
        }
        catch (IOException)
        {
            throw Failed(operation, "broke off", started);
        }
    }

    public void Dispose() => _client.Dispose();

    private static GitHubSourceException TooLarge(long maxBytes) =>
        new(GitHubSourceFailure.TooLarge, string.Create(CultureInfo.InvariantCulture, $"The archive is larger than {maxBytes / (1024 * 1024)} MiB (Functions:GitHub:MaxArchiveMb)."));

    private static HttpRequestMessage NewRequest(HttpMethod method, Uri url, string accept)
    {
        var request = new HttpRequestMessage(method, url) { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact };
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", accept);
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", ApiVersion);
        request.Options.Set(Untraced, true);
        return request;
    }

    /// <summary>The request option that keeps a request out of traces; the same name <c>Orvano.ServiceDefaults</c> filters on.</summary>
    public static readonly HttpRequestOptionsKey<bool> Untraced = new("Orvano.Untraced");

    private static async Task<GitHubReply> ReadReplyAsync(HttpResponseMessage answer, CancellationToken cancellationToken)
    {
        var status = (int)answer.StatusCode;
        var buffer = new byte[MaxJsonBytes + 1];
        var read = 0;
        await using (var body = await answer.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        {
            int n;
            while (read < buffer.Length && (n = await body.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false)) > 0)
            {
                read += n;
            }
        }

        if (read > MaxJsonBytes)
        {
            throw new GitHubSourceException(GitHubSourceFailure.Unavailable, "GitHub's answer was larger than Orvano reads.");
        }

        JsonElement? json = null;
        string? text = null;
        if (read > 0)
        {
            text = Encoding.UTF8.GetString(buffer, 0, read);
            var media = answer.Content.Headers.ContentType?.MediaType ?? "";
            if (media.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    using var document = JsonText.Parse(buffer.AsMemory(0, read), new JsonDocumentOptions { MaxDepth = 64 });
                    json = document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    json = null;
                }
            }
        }

        return new GitHubReply(status, json, text, Header(answer, "retry-after"), Header(answer, "x-ratelimit-remaining"), Header(answer, "x-ratelimit-reset"),
            answer.Headers.Location);
    }

    private static string? Header(HttpResponseMessage answer, string name) =>
        answer.Headers.NonValidated.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private void Record(string operation, int status, HttpResponseMessage answer, long started)
    {
        var outcome = status switch
        {
            >= 200 and < 400 => "ok",
            404 => "not_found",
            429 => "rate_limited",
            401 or 403 or 422 => "forbidden",
            _ => "unavailable",
        };
        _metrics.Request(operation, outcome, Stopwatch.GetElapsedTime(started));
        var requestId = Header(answer, "x-github-request-id") ?? "-";
        if (requestId.Length > 64 || requestId.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '.')))
        {
            requestId = "-";
        }

        Log.Answered(_logger, operation, status, requestId);
    }

    private GitHubSourceException Failed(string operation, string what, long started)
    {
        _metrics.Request(operation, "unavailable", Stopwatch.GetElapsedTime(started));
        Log.NoAnswer(_logger, operation, what);
        return new GitHubSourceException(GitHubSourceFailure.Unavailable, $"The call to GitHub {what}.");
    }

    private static string VersionText()
    {
        var version = typeof(GitHubClient).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(GitHubClient).Assembly.GetName().Version?.ToString() ?? "0.0.0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus >= 0 ? version[..plus] : version;
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "GitHub {Operation} answered {Status} (x-github-request-id {RequestId})")]
        public static partial void Answered(ILogger logger, string operation, int status, string requestId);

        [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "GitHub {Operation} {What}")]
        public static partial void NoAnswer(ILogger logger, string operation, string what);
    }
}
