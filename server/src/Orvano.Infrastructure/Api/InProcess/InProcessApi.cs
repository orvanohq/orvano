using System.Diagnostics;
using System.IO.Pipelines;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Net.Http.Headers;
using Orvano.Infrastructure.Api.Requests;

namespace Orvano.Infrastructure.Api.InProcess;

/// <summary>
/// One request sent through the <c>/v1</c> pipeline inside the process (spec 0035, "In process requests").
/// </summary>
/// <param name="Operation">The operation the request is for; the branch refuses any other matched endpoint with <c>404</c>.</param>
/// <param name="Method">The HTTP method.</param>
/// <param name="Path">The path, under <c>/v1</c>, unescaped.</param>
/// <param name="Query">The query string, already encoded.</param>
/// <param name="Body">The JSON body, or null for none.</param>
/// <param name="Headers">The request headers (an allow list the caller builds).</param>
/// <param name="MaxResponseBytes">Keep at most this many body bytes and mark the answer truncated, or null to keep all.</param>
public sealed record InProcessRequest(
    string Operation,
    string Method,
    PathString Path,
    QueryString Query,
    byte[]? Body,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    int? MaxResponseBytes)
{
    /// <summary>Features the caller puts on the inner context (the MCP tool call marker), keyed by their type; no header can set them.</summary>
    public IReadOnlyDictionary<Type, object> Features { get; init; } = new Dictionary<Type, object>();
}

/// <summary>The answer of an in process request.</summary>
/// <param name="Status">The HTTP status.</param>
/// <param name="ContentType">The <c>Content-Type</c>, or null.</param>
/// <param name="Headers">The response headers, one value each (joined with commas).</param>
/// <param name="Body">The body bytes, at most the cap.</param>
/// <param name="Truncated">The body was longer than the cap; the rest was dropped.</param>
public sealed record InProcessResponse(int Status, string? ContentType, IReadOnlyDictionary<string, string> Headers, byte[] Body, bool Truncated);

/// <summary>
/// Runs a request through a second instance of the <c>/v1</c> pipeline, inside the process (spec 0035): every stage from
/// stage 2 on, in the same order, then the endpoint, exactly as an HTTP request would. Only the MCP server uses it
/// (<c>InProcessApiAllowListTests</c>).
/// </summary>
public sealed class InProcessApi : IDisposable
{
    /// <summary>The name of the span each request runs in.</summary>
    public const string ActivityName = "orvano.mcp.tool_call";

    private readonly IServiceScopeFactory _scopes;
    private readonly IHttpContextFactory _contexts;
    private readonly ActivitySource _activities;
    private Lazy<RequestDelegate>? _pipeline;

    /// <summary>Creates the runner; <c>UseOrvanoApi</c> attaches the pipeline.</summary>
    public InProcessApi(IServiceScopeFactory scopes, IHttpContextFactory contexts, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        _scopes = scopes;
        _contexts = contexts;
        _activities = new ActivitySource(environment.ApplicationName);
    }

    /// <summary>Releases the span source.</summary>
    public void Dispose() => _activities.Dispose();

    internal void Attach(Func<RequestDelegate> build) =>
        _pipeline = new Lazy<RequestDelegate>(build, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Sends <paramref name="request"/> as the caller of <paramref name="outer"/>: the inner request gets the outer
    /// request's scheme, host and client address, and only the headers <paramref name="request"/> lists. It runs on a
    /// clean execution context, so the outer request's <c>HttpContext</c> accessor value and log scopes stay as they were.
    /// <paramref name="cancellationToken"/> aborts the inner request (the caller's timeout), nothing else does.
    /// </summary>
    public Task<InProcessResponse> SendAsync(HttpContext outer, InProcessRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outer);
        ArgumentNullException.ThrowIfNull(request);
        if (!ApiPaths.IsV1(request.Path))
        {
            throw new InvalidOperationException($"An in process request must stay under /v1, not {request.Path}.");
        }

        var authorization = request.Headers.Where(h => string.Equals(h.Key, HeaderNames.Authorization, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).ToList();
        if (authorization is not [{ } bearer] || !bearer.StartsWith("Bearer ora_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("An in process request carries exactly one agent token (Authorization: Bearer ora_...).");
        }

        var pipeline = _pipeline ?? throw new InvalidOperationException("UseOrvanoApi has not attached the in process pipeline.");
        var scheme = outer.Request.Scheme;
        var host = outer.Request.Host;
        var clientIp = outer.Features.Get<RequestContextFeature>()?.ClientIp ?? outer.Connection.RemoteIpAddress;
        var parent = Activity.Current?.Context ?? default;

        // The flow is suppressed only around the synchronous Task.Run call: the inner request starts with no AsyncLocal
        // of the outer one (HttpContext accessor, log scopes, Activity), and the outer flow is restored at once.
        Task<InProcessResponse> task;
        using (ExecutionContext.SuppressFlow())
        {
            task = Task.Run(() => RunAsync(pipeline.Value, request, scheme, host, clientIp, parent, cancellationToken), CancellationToken.None);
        }

        return task;
    }

    private async Task<InProcessResponse> RunAsync(RequestDelegate pipeline, InProcessRequest request, string scheme, HostString host, IPAddress? clientIp,
        ActivityContext parent, CancellationToken cancellationToken)
    {
        using var activity = _activities.StartActivity(ActivityName, ActivityKind.Internal, parent);
        if (activity is not null && request.Features.TryGetValue(typeof(McpToolCallFeature), out var tool) && tool is McpToolCallFeature mcp)
        {
            activity.SetTag("orvano.mcp.tool", mcp.Tool);
        }

        var features = new FeatureCollection();
        var requestFeature = new HttpRequestFeature
        {
            Protocol = "HTTP/1.1",
            Method = request.Method,
            Scheme = scheme,
            PathBase = "",
            Path = request.Path.Value ?? "",
            QueryString = request.Query.Value ?? "",
            RawTarget = request.Path.ToUriComponent() + request.Query.ToUriComponent(),
            Body = request.Body is null ? Stream.Null : new MemoryStream(request.Body, writable: false),
        };
        requestFeature.Headers[HeaderNames.Host] = host.ToString();
        foreach (var (name, value) in request.Headers)
        {
            requestFeature.Headers.Append(name, value);
        }

        if (request.Body is not null)
        {
            requestFeature.Headers.ContentType = "application/json";
            requestFeature.Headers.ContentLength = request.Body.Length;
        }

        features.Set<IHttpRequestFeature>(requestFeature);
        features.Set<IHttpRequestBodyDetectionFeature>(new BodyDetection(request.Body is not null));
        using var response = new InProcessResponseFeature(request.MaxResponseBytes);
        features.Set<IHttpResponseFeature>(response);
        features.Set<IHttpResponseBodyFeature>(response);
        features.Set<IHttpConnectionFeature>(new HttpConnectionFeature
        {
            ConnectionId = "in-process",
            RemoteIpAddress = clientIp,
            LocalIpAddress = IPAddress.Loopback,
        });
        using var aborted = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        features.Set<IHttpRequestLifetimeFeature>(new Lifetime(aborted));
        features.Set<IHttpRequestIdentifierFeature>(new HttpRequestIdentifierFeature());
        features.Set(new InProcessOperationFeature(request.Operation));
        foreach (var extra in request.Features)
        {
            features[extra.Key] = extra.Value;
        }

        await using var scope = _scopes.CreateAsyncScope();
        var context = _contexts.Create(features);
        try
        {
            context.RequestServices = scope.ServiceProvider;
            try
            {
                await pipeline(context).ConfigureAwait(false);
                await response.StartAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                await response.CompleteCallbacksAsync().ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, values) in response.Headers)
            {
                headers[name] = values.ToString();
            }

            return new InProcessResponse(response.StatusCode, response.Headers.ContentType.ToString() is { Length: > 0 } type ? type : null, headers,
                response.Captured, response.Truncated);
        }
        finally
        {
            _contexts.Dispose(context);
        }
    }

    private sealed class BodyDetection(bool canHaveBody) : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody { get; } = canHaveBody;
    }

    private sealed class Lifetime(CancellationTokenSource source) : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; } = source.Token;

        public void Abort() => source.Cancel();
    }
}

/// <summary>
/// The inner response: it runs <c>OnStarting</c> callbacks before the first body write or at the end, and
/// <c>OnCompleted</c> callbacks after, as a server does, and keeps at most the cap of body bytes.
/// </summary>
internal sealed class InProcessResponseFeature : IHttpResponseFeature, IHttpResponseBodyFeature, IDisposable
{
    private readonly Stack<(Func<object, Task> Callback, object State)> _starting = new();
    private readonly Stack<(Func<object, Task> Callback, object State)> _completed = new();
    private readonly CappedStream _body;
    private PipeWriter? _writer;

    public InProcessResponseFeature(int? cap)
    {
        _body = new CappedStream(this, cap);
        Body = _body;
    }

    public int StatusCode { get; set; } = StatusCodes.Status200OK;

    public string? ReasonPhrase { get; set; }

    public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();

    public Stream Body { get; set; }

    public bool HasStarted { get; private set; }

    public Stream Stream => _body;

    public PipeWriter Writer => _writer ??= PipeWriter.Create(_body, new StreamPipeWriterOptions(leaveOpen: true));

    public byte[] Captured => _body.Captured;

    public bool Truncated => _body.Truncated;

    public void Dispose() => _body.Dispose();

    public void OnStarting(Func<object, Task> callback, object state)
    {
        if (HasStarted)
        {
            throw new InvalidOperationException("The response has already started.");
        }

        _starting.Push((callback, state));
    }

    public void OnCompleted(Func<object, Task> callback, object state) => _completed.Push((callback, state));

    public void DisableBuffering()
    {
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (HasStarted)
        {
            return;
        }

        while (_starting.TryPop(out var entry))
        {
            await entry.Callback(entry.State).ConfigureAwait(false);
        }

        HasStarted = true;
    }

    public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) =>
        SendFileFallback.SendFileAsync(_body, path, offset, count, cancellationToken);

    public async Task CompleteAsync()
    {
        await StartAsync().ConfigureAwait(false);
        if (_writer is not null)
        {
            await _writer.FlushAsync().ConfigureAwait(false);
        }
    }

    public async Task CompleteCallbacksAsync()
    {
        if (_writer is not null)
        {
            await _writer.FlushAsync().ConfigureAwait(false);
        }

        while (_completed.TryPop(out var entry))
        {
            await entry.Callback(entry.State).ConfigureAwait(false);
        }
    }

    /// <summary>A write only stream that starts the response on its first write and keeps at most the cap, dropping the rest without throwing.</summary>
    private sealed class CappedStream(InProcessResponseFeature owner, int? cap) : Stream
    {
        private readonly MemoryStream _kept = new();

        public byte[] Captured => _kept.ToArray();

        public bool Truncated { get; private set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _kept.Length;

        public override long Position { get => _kept.Length; set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) => owner.StartAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            owner.StartAsync().GetAwaiter().GetResult();
            Keep(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await owner.StartAsync(cancellationToken).ConfigureAwait(false);
            Keep(buffer.Span);
        }

        private void Keep(ReadOnlySpan<byte> buffer)
        {
            var room = cap is { } max ? (int)Math.Max(0, max - _kept.Length) : buffer.Length;
            if (buffer.Length > room)
            {
                Truncated = true;
            }

            _kept.Write(buffer[..Math.Min(room, buffer.Length)]);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _kept.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
