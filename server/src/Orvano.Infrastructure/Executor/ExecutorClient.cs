using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Orvano.Wire.Errors;
using Orvano.Wire.Sandbox;

namespace Orvano.Infrastructure.Executor;

/// <summary>
/// How <c>orvano</c> calls the executor's control API (spec 0053, AC-12). Every call carries the executor token. The
/// Functions and Sites modules (spec 0082) build, deploy and call through it; nothing else talks to the executor.
/// </summary>
public interface IExecutorClient
{
    /// <summary>What the executor knows about Docker, the runtime and its containers.</summary>
    Task<SandboxStatus> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>Runs a build. Each log line goes to <paramref name="onLog"/> as it arrives; the answer is the result line.</summary>
    Task<SandboxBuildLine> BuildAsync(SandboxBuildRequest spec, Stream sourceTar, Func<SandboxBuildLine, Task>? onLog, CancellationToken cancellationToken) =>
        BuildAsync(spec, sourceTar, null, onLog, cancellationToken);

    /// <summary>
    /// Runs a build. <paramref name="onStarted"/> runs when the executor's <c>started</c> line arrives, the moment the
    /// build container runs (spec 0055, AC-16); each log line then goes to <paramref name="onLog"/> as it arrives; the
    /// answer is the result line. The call has no overall timeout: cancel it to stop the build.
    /// </summary>
    Task<SandboxBuildLine> BuildAsync(SandboxBuildRequest spec, Stream sourceTar, Func<Task>? onStarted, Func<SandboxBuildLine, Task>? onLog,
        CancellationToken cancellationToken);

    /// <summary>Calls a built function image.</summary>
    Task<SandboxInvocationResult> InvokeAsync(SandboxInvocationRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Sends one request to a site's instances (spec 0082, AC-9): <paramref name="body"/> streams as the call's body, and
    /// the answer holds the instance's status and headers and its body as a stream. Dispose the answer when done. A
    /// problem before the head throws <see cref="ExecutorProblemException"/>; a break after it ends the body stream with
    /// an <see cref="IOException"/>.
    /// </summary>
    Task<ExecutorSiteAnswer> SiteRequestAsync(SandboxSiteRequest request, Stream? body, long? bodyLength, CancellationToken cancellationToken);

    /// <summary>Takes the site instances' buffered log lines and drop counts (spec 0082, AC-12).</summary>
    Task<SandboxSiteLogs> DrainSiteLogsAsync(CancellationToken cancellationToken);

    /// <summary>Removes one function image and any container running it.</summary>
    Task DeleteImageAsync(string projectId, string buildId, CancellationToken cancellationToken);

    /// <summary>
    /// The ID of a build's run image (a function build's, or a Next.js deployment's), or null when the executor has no
    /// such image (spec 0092, AC-18). The executor names the image from the two IDs itself.
    /// </summary>
    Task<string?> FindImageAsync(string projectId, string buildId, CancellationToken cancellationToken);

    /// <summary>Removes every container, image and network of a project.</summary>
    Task ForgetProjectAsync(string projectId, CancellationToken cancellationToken);
}

/// <summary>A site instance's answer (spec 0082, AC-9): its head, then its body as it comes.</summary>
public sealed class ExecutorSiteAnswer : IAsyncDisposable
{
    private readonly IDisposable _owner;

    /// <summary>Makes an answer that owns <paramref name="owner"/> (the HTTP response).</summary>
    public ExecutorSiteAnswer(SandboxSiteHead head, Stream body, IDisposable owner)
    {
        Head = head;
        Body = body;
        _owner = owner;
    }

    /// <summary>The instance's status, headers, cold start and sandbox ID.</summary>
    public SandboxSiteHead Head { get; }

    /// <summary>The instance's body bytes.</summary>
    public Stream Body { get; }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await Body.DisposeAsync();
        _owner.Dispose();
    }
}

/// <summary>The executor could not be reached.</summary>
public sealed class ExecutorUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The executor answered with a problem.</summary>
public sealed class ExecutorProblemException(Problem problem) : Exception($"{problem.Code}: {problem.Detail}")
{
    /// <summary>The executor's problem.</summary>
    public Problem Problem { get; } = problem;
}

/// <summary>The typed client of the executor's control API.</summary>
public sealed class ExecutorClient(HttpClient http, IOptions<ExecutorOptions> options) : IExecutorClient
{
    /// <summary>The longest one drain of the site logs may take. It answers at once, so a longer wait is a dead executor.</summary>
    internal TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Sets the base address and timeout of the named client this class uses.</summary>
    public static void Configure(HttpClient http, ExecutorOptions options)
    {
        http.BaseAddress = new Uri(options.BaseUrl!.TrimEnd('/') + "/");
        http.Timeout = Timeout.InfiniteTimeSpan;
    }

    /// <summary>The primary handler: no proxy, no redirect, no cookies.</summary>
    public static SocketsHttpHandler Handler() => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
    };

    public async Task<SandboxStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, "v1/sandbox/status", null, cancellationToken);
        return await ReadAsync(response, SandboxJsonContext.Default.SandboxStatus, cancellationToken);
    }

    public Task<SandboxBuildLine> BuildAsync(SandboxBuildRequest spec, Stream sourceTar, Func<SandboxBuildLine, Task>? onLog,
        CancellationToken cancellationToken) => BuildAsync(spec, sourceTar, null, onLog, cancellationToken);

    public async Task<SandboxBuildLine> BuildAsync(SandboxBuildRequest spec, Stream sourceTar, Func<Task>? onStarted,
        Func<SandboxBuildLine, Task>? onLog, CancellationToken cancellationToken)
    {
        using var form = new MultipartFormDataContent();
        var specPart = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(spec, SandboxJsonContext.Default.SandboxBuildRequest));
        specPart.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        form.Add(specPart, "spec");
        var sourcePart = new StreamContent(sourceTar);
        sourcePart.Headers.ContentType = new MediaTypeHeaderValue("application/x-tar");
        form.Add(sourcePart, "source", "source.tar");

        using var response = await SendAsync(HttpMethod.Post, "v1/sandbox/builds", form, cancellationToken, HttpCompletionOption.ResponseHeadersRead);
        await EnsureAsync(response, cancellationToken);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationToken), Encoding.UTF8);
        while (await reader.ReadLineAsync(cancellationToken) is { } text)
        {
            if (text.Length == 0)
            {
                continue;
            }

            var line = JsonSerializer.Deserialize(text, SandboxJsonContext.Default.SandboxBuildLine)
                ?? throw new ExecutorUnavailableException("The executor sent an empty build line.");
            if (line.IsResult)
            {
                return line;
            }

            if (line.IsStarted)
            {
                if (onStarted is not null)
                {
                    await onStarted();
                }

                continue;
            }

            if (onLog is not null)
            {
                await onLog(line);
            }
        }

        throw new ExecutorUnavailableException("The build stream ended without a result line.");
    }

    public async Task<SandboxInvocationResult> InvokeAsync(SandboxInvocationRequest request, CancellationToken cancellationToken)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(request, SandboxJsonContext.Default.SandboxInvocationRequest));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await SendAsync(HttpMethod.Post, "v1/sandbox/invocations", content, cancellationToken);
        return await ReadAsync(response, SandboxJsonContext.Default.SandboxInvocationResult, cancellationToken);
    }

    /// <summary>The longest head line the client reads.</summary>
    public const int MaxHeadBytes = 256 * 1024;

    public async Task<ExecutorSiteAnswer> SiteRequestAsync(SandboxSiteRequest request, Stream? body, long? bodyLength, CancellationToken cancellationToken)
    {
        HttpContent content;
        if (body is null)
        {
            content = new ByteArrayContent([]);
        }
        else
        {
            content = new StreamContent(body);
            content.Headers.ContentLength = bodyLength;
        }

        var spec = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(request, SandboxJsonContext.Default.SandboxSiteRequest))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var response = await SendAsync(HttpMethod.Post, "v1/sandbox/site_requests", content, cancellationToken,
            HttpCompletionOption.ResponseHeadersRead, (SandboxSiteRequests.SpecHeader, spec));
        try
        {
            await EnsureAsync(response, cancellationToken);
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var (line, rest) = await ReadHeadLineAsync(stream, cancellationToken);
            var head = JsonSerializer.Deserialize(line, SandboxJsonContext.Default.SandboxSiteHead)
                ?? throw new ExecutorUnavailableException("The executor sent an empty head.");
            return new ExecutorSiteAnswer(head, new PrefixedStream(rest, stream), response);
        }
        catch (Exception e) when (e is IOException or JsonException or HttpRequestException)
        {
            response.Dispose();
            throw new ExecutorUnavailableException("The executor's site answer broke before its head.", e);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public async Task<SandboxSiteLogs> DrainSiteLogsAsync(CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(DrainTimeout);
        try
        {
            using var response = await SendAsync(HttpMethod.Post, "v1/sandbox/site_logs/drain", new ByteArrayContent([]), limit.Token);
            return await ReadAsync(response, SandboxJsonContext.Default.SandboxSiteLogs, limit.Token);
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ExecutorUnavailableException("The executor did not answer in time.", e);
        }
    }

    private static async Task<(byte[] Line, ReadOnlyMemory<byte> Remainder)> ReadHeadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        var filled = 0;
        while (true)
        {
            var newline = Array.IndexOf(buffer, (byte)'\n', 0, filled);
            if (newline >= 0)
            {
                return (buffer[..newline], buffer.AsMemory(newline + 1, filled - newline - 1));
            }

            if (filled == buffer.Length)
            {
                if (buffer.Length >= MaxHeadBytes)
                {
                    throw new IOException("The head line is too long.");
                }

                Array.Resize(ref buffer, buffer.Length * 2);
            }

            var read = await stream.ReadAsync(buffer.AsMemory(filled), cancellationToken);
            if (read == 0)
            {
                throw new IOException("The answer ended before its head line.");
            }

            filled += read;
        }
    }

    /// <summary>Bytes already read past the head line, then the rest of the answer.</summary>
    private sealed class PrefixedStream(ReadOnlyMemory<byte> prefix, Stream rest) : Stream
    {
        private ReadOnlyMemory<byte> _prefix = prefix;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (!_prefix.IsEmpty)
            {
                var n = Math.Min(buffer.Length, _prefix.Length);
                _prefix.Span[..n].CopyTo(buffer);
                _prefix = _prefix[n..];
                return n;
            }

            return rest.Read(buffer);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_prefix.IsEmpty)
            {
                var n = Math.Min(buffer.Length, _prefix.Length);
                _prefix[..n].CopyTo(buffer);
                _prefix = _prefix[n..];
                return ValueTask.FromResult(n);
            }

            return rest.ReadAsync(buffer, cancellationToken);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                rest.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    public async Task DeleteImageAsync(string projectId, string buildId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Delete,
            $"v1/sandbox/images/{Uri.EscapeDataString(projectId)}/{Uri.EscapeDataString(buildId)}", null, cancellationToken);
        await EnsureAsync(response, cancellationToken);
    }

    public async Task<string?> FindImageAsync(string projectId, string buildId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get,
            $"v1/sandbox/images/{Uri.EscapeDataString(projectId)}/{Uri.EscapeDataString(buildId)}", null, cancellationToken);
        try
        {
            return (await ReadAsync(response, SandboxJsonContext.Default.SandboxImage, cancellationToken)).ImageId;
        }
        catch (ExecutorProblemException problem) when (problem.Problem.Code == SandboxErrors.ImageNotFound.Code)
        {
            return null;
        }
    }

    public async Task ForgetProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"v1/sandbox/projects/{Uri.EscapeDataString(projectId)}", null, cancellationToken);
        await EnsureAsync(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, (string Name, string Value)? header = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.Token);
        if (header is { } extra)
        {
            request.Headers.TryAddWithoutValidation(extra.Name, extra.Value);
        }

        try
        {
            return await http.SendAsync(request, completion, cancellationToken);
        }
        catch (HttpRequestException e)
        {
            throw new ExecutorUnavailableException("The executor could not be reached.", e);
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            // The connect timeout of the handler, which .NET throws as a canceled task.
            throw new ExecutorUnavailableException("The executor could not be reached in time.", e);
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info,
        CancellationToken cancellationToken)
    {
        await EnsureAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync(info, cancellationToken)
            ?? throw new ExecutorUnavailableException("The executor sent an empty answer.");
    }

    private static async Task EnsureAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        Problem? problem = null;
        try
        {
            problem = await response.Content.ReadFromJsonAsync(SandboxJsonContext.Default.Problem, cancellationToken);
        }
        catch (JsonException)
        {
            // Not a problem body.
        }

        if (problem is not null)
        {
            throw new ExecutorProblemException(problem);
        }

        throw new ExecutorUnavailableException(
            $"The executor answered {(int)response.StatusCode} {response.StatusCode.ToString()}" +
            (response.StatusCode == HttpStatusCode.BadGateway ? " (no executor behind the address)" : ""));
    }
}
