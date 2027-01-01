using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Orvano.Executor.Docker;

/// <summary>
/// The executor's only way to Docker (spec 0053): a small client for the Engine API routes docker-guard and the socket proxy allow,
/// always on API version 1.44, over <c>Executor:Docker:Url</c>. Containers, networks and images are always named in
/// paths by their <c>orvano-sb-</c> names, never by ID, because the proxy allows only those names.
/// </summary>
internal sealed class DockerClient(HttpClient http, Microsoft.Extensions.Options.IOptions<ExecutorSettings> options)
{
    /// <summary>The API version every request names.</summary>
    public const string ApiVersion = "1.44";

    private const string Prefix = "/v" + ApiVersion;

    private static DockerJsonContext Json => DockerJsonContext.Default;

    public async Task<DockerVersion> VersionAsync(CancellationToken ct) =>
        await GetAsync("/version", Json.DockerVersion, ct) ?? throw new DockerException(HttpStatusCode.NotFound, "no version");

    public async Task<DockerInfo> InfoAsync(CancellationToken ct) =>
        await GetAsync("/info", Json.DockerInfo, ct) ?? throw new DockerException(HttpStatusCode.NotFound, "no info");

    public async Task<string> CreateContainerAsync(string name, ContainerCreateBody body, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, $"/containers/create?name={Uri.EscapeDataString(name)}",
            JsonContent(body, Json.ContainerCreateBody), ct);
        var created = await ReadAsync(response, Json.CreatedResponse, ct);
        return created.Id;
    }

    public async Task StartAsync(string name, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, $"/containers/{Name(name)}/start", null, ct);
        await EnsureAsync(response, ct, HttpStatusCode.NotModified);
    }

    /// <summary>Kills a container; a missing or stopped one is not an error.</summary>
    public async Task KillAsync(string name, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, $"/containers/{Name(name)}/kill", null, ct);
        await EnsureAsync(response, ct, HttpStatusCode.NotFound, HttpStatusCode.Conflict);
    }

    /// <summary>
    /// Removes a container by force; a missing one is not an error. Docker's answer that a removal is already in progress
    /// (409) is an error: the container may still run, so the caller asks again until it is gone.
    /// </summary>
    public async Task RemoveContainerAsync(string name, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"/containers/{Name(name)}?force=true&v=true", null, ct);
        await EnsureAsync(response, ct, HttpStatusCode.NotFound);
    }

    /// <summary>Inspects a container, or answers null when it does not exist.</summary>
    public async Task<ContainerInspect?> InspectContainerAsync(string name, bool size, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/containers/{Name(name)}/json{(size ? "?size=true" : "")}", null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ReadAsync(response, Json.ContainerInspect, ct);
    }

    /// <summary>Waits until a container stops and answers its exit code.</summary>
    public async Task<long> WaitAsync(string name, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, $"/containers/{Name(name)}/wait", null, ct, HttpCompletionOption.ResponseHeadersRead);
        var wait = await ReadAsync(response, Json.WaitResponse, ct);
        return wait.StatusCode;
    }

    /// <summary>
    /// Opens a container's log stream (stdout and stderr, multiplexed, following). With <paramref name="timestamps"/> each
    /// message starts with its RFC 3339 time and a space; <paramref name="since"/> (Unix seconds with a fraction) skips
    /// older messages (spec 0062, AC-12).
    /// </summary>
    public async Task<Stream> FollowLogsAsync(string name, CancellationToken ct, bool timestamps = false, string? since = null)
    {
        var query = "follow=true&stdout=true&stderr=true" + (timestamps ? "&timestamps=true" : "")
            + (since is null ? "" : "&since=" + Uri.EscapeDataString(since));
        var response = await SendAsync(HttpMethod.Get, $"/containers/{Name(name)}/logs?{query}", null, ct,
            HttpCompletionOption.ResponseHeadersRead);
        try
        {
            await EnsureAsync(response, ct);
            return new OwningStream(await response.Content.ReadAsStreamAsync(ct), response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>Copies a tar into a created container at <paramref name="path"/>.</summary>
    public async Task PutArchiveAsync(string name, string path, Stream tar, CancellationToken ct)
    {
        var content = new StreamContent(tar);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-tar");
        using var response = await SendAsync(HttpMethod.Put, $"/containers/{Name(name)}/archive?path={Uri.EscapeDataString(path)}", content, ct,
            unbounded: true);
        await EnsureAsync(response, ct);
    }

    /// <summary>Every container, running or not, that carries <paramref name="label"/> (a <c>key</c> or <c>key=value</c>).</summary>
    public async Task<List<ContainerSummary>> ListContainersAsync(string label, CancellationToken ct) =>
        await GetAsync($"/containers/json?all=true&filters={Filter("label", label)}", Json.ListContainerSummary, ct) ?? [];

    public async Task<List<NetworkSummary>> ListNetworksAsync(CancellationToken ct) =>
        await GetAsync("/networks", Json.ListNetworkSummary, ct) ?? [];

    /// <summary>Inspects a network, or answers null when it does not exist.</summary>
    public async Task<NetworkSummary?> InspectNetworkAsync(string name, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/networks/{Name(name)}", null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ReadAsync(response, Json.NetworkSummary, ct);
    }

    /// <summary>Creates a network; <c>409</c> (the name or subnet is taken) surfaces as <see cref="DockerException"/>.</summary>
    public async Task CreateNetworkAsync(NetworkCreateBody body, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "/networks/create", JsonContent(body, Json.NetworkCreateBody), ct);
        await EnsureAsync(response, ct);
    }

    public async Task ConnectAsync(string network, string container, string? ipv4, CancellationToken ct)
    {
        var body = new NetworkConnectBody(container, ipv4 is null ? null : new EndpointSettings { IPAMConfig = new EndpointIpamConfig(ipv4) });
        using var response = await SendAsync(HttpMethod.Post, $"/networks/{Name(network)}/connect", JsonContent(body, Json.NetworkConnectBody), ct);
        await EnsureAsync(response, ct);
    }

    /// <summary>Disconnects a container; a missing network or container is not an error.</summary>
    public async Task DisconnectAsync(string network, string container, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, $"/networks/{Name(network)}/disconnect",
            JsonContent(new NetworkDisconnectBody(container, true), Json.NetworkDisconnectBody), ct);
        try
        {
            await EnsureAsync(response, ct, HttpStatusCode.NotFound, HttpStatusCode.Forbidden);
        }
        catch (DockerException e) when (e.Message.Contains("is not connected", StringComparison.OrdinalIgnoreCase))
        {
            // A restarted executor is a new container that never joined its old networks: nothing to leave.
        }
    }

    /// <summary>Removes a network; a missing one is not an error, one still in use surfaces as <see cref="DockerException"/>.</summary>
    public async Task RemoveNetworkAsync(string name, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"/networks/{Name(name)}", null, ct);
        await EnsureAsync(response, ct, HttpStatusCode.NotFound);
    }

    /// <summary>Inspects an image by reference or <c>sha256:</c> ID, or answers null when it does not exist.</summary>
    public async Task<ImageInspect?> InspectImageAsync(string reference, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/images/{reference}/json", null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ReadAsync(response, Json.ImageInspect, ct);
    }

    /// <summary>Pulls an image and waits for the pull to end; an error line in the progress stream throws.</summary>
    public async Task PullAsync(string reference, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, $"/images/create?fromImage={Uri.EscapeDataString(reference)}", null, ct,
            HttpCompletionOption.ResponseHeadersRead);
        await EnsureAsync(response, ct);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct), Encoding.UTF8);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Contains("\"error\"", StringComparison.Ordinal))
            {
                throw new DockerException(HttpStatusCode.BadGateway, "the image pull failed");
            }
        }
    }

    /// <summary>Commits a container to <paramref name="repo"/>:<paramref name="tag"/> and answers the image ID.</summary>
    public async Task<string> CommitAsync(string container, string repo, string tag, CommitBody body, CancellationToken ct)
    {
        var path = $"/commit?container={Uri.EscapeDataString(container)}&repo={Uri.EscapeDataString(repo)}&tag={Uri.EscapeDataString(tag)}&pause=false";
        using var response = await SendAsync(HttpMethod.Post, path, JsonContent(body, Json.CommitBody), ct, unbounded: true);
        var created = await ReadAsync(response, Json.CreatedResponse, ct);
        return created.Id;
    }

    public async Task<List<ImageSummary>> ListImagesAsync(string label, CancellationToken ct) =>
        await GetAsync($"/images/json?filters={Filter("label", label)}", Json.ListImageSummary, ct) ?? [];

    /// <summary>Removes an image by <c>repo:tag</c>; a missing one is not an error.</summary>
    public async Task RemoveImageAsync(string repoTag, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"/images/{repoTag}?force=true", null, ct);
        await EnsureAsync(response, ct, HttpStatusCode.NotFound, HttpStatusCode.Conflict);
    }

    private static string Name(string name) => Uri.EscapeDataString(name);

    private static string Filter(string key, string value)
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, string[]> { [key] = [value] }, Json.DictionaryStringStringArray);
        return Uri.EscapeDataString(json);
    }

    private static ByteArrayContent JsonContent<T>(T value, JsonTypeInfo<T> info)
    {
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(value, info));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    private async Task<T?> GetAsync<T>(string path, JsonTypeInfo<T> info, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, ct);
        return await ReadAsync(response, info, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, bool unbounded = false)
    {
        using var request = new HttpRequestMessage(method, Prefix + path) { Content = content };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!unbounded && completion == HttpCompletionOption.ResponseContentRead)
        {
            timeout.CancelAfter(options.Value.Docker.Timeout);
        }

        var started = Stopwatch.GetTimestamp();
        try
        {
            var response = await http.SendAsync(request, completion, timeout.Token);
            if (response.StatusCode == HttpStatusCode.BadGateway)
            {
                // docker-guard answers for a socket proxy it cannot reach, and the socket proxy for a silent Docker.
                response.Dispose();
                throw new DockerUnavailableException($"{method} {Route(path)} found no Docker behind docker-guard", null);
            }

            return response;
        }
        catch (HttpRequestException e)
        {
            throw new DockerUnavailableException($"{method} {Route(path)} failed after {Elapsed(started)} ms: {e.Message}", e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new DockerUnavailableException($"{method} {Route(path)} got no answer within {Elapsed(started)} ms", e);
        }
    }

    // The call without its query string, which can carry a commit's changes: only the route reaches a log.
    private static string Route(string path) => path.Split('?', 2)[0];

    private static long Elapsed(long started) => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> info, CancellationToken ct)
    {
        await EnsureAsync(response, ct);
        var value = await response.Content.ReadFromJsonAsync(info, ct);
        return value ?? throw new DockerException(response.StatusCode, "empty answer");
    }

    private static async Task EnsureAsync(HttpResponseMessage response, CancellationToken ct, params HttpStatusCode[] alsoFine)
    {
        if (response.IsSuccessStatusCode || alsoFine.Contains(response.StatusCode))
        {
            return;
        }

        string? message = null;
        try
        {
            var error = await response.Content.ReadFromJsonAsync(Json.DockerError, ct);
            message = error?.Message;
        }
        catch (JsonException)
        {
            // The socket proxy answers its own refusals in plain text.
        }

        throw new DockerException(response.StatusCode, message ?? response.ReasonPhrase ?? "Docker refused the request");
    }

    /// <summary>A response stream that disposes its response with it.</summary>
    private sealed class OwningStream(Stream inner, HttpResponseMessage owner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
                owner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>Docker answered with an error status.</summary>
internal sealed class DockerException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>Docker did not answer through docker-guard and the socket proxy; the message names the call and how long it waited.</summary>
internal sealed class DockerUnavailableException(string message, Exception? inner) : Exception(message, inner);
