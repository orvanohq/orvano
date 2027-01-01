using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;
using Orvano.Wire.Json;

namespace Orvano.Executor.Guard;

/// <summary>
/// Passes the requests <see cref="GuardRoutes"/> and <see cref="GuardBodies"/> accept to the socket proxy and streams the
/// answers back (spec 0101, AC-12). No header of the request goes on. A refusal is a <c>403</c> in Docker's error shape and
/// a warning that names the field, never its value.
/// </summary>
internal sealed class GuardProxy(HttpClient http, ExecutorCaller executor, GuardSettings settings, ILogger<GuardProxy> logger)
{
    private const int MaxBodyBytes = 2 * 1024 * 1024;

    private static readonly JsonDocumentOptions Strict = new() { MaxDepth = 8 };

    public async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        try
        {
            if (!await executor.IsAsync(context.Connection.RemoteIpAddress, context.RequestAborted))
            {
                throw new GuardRefusal("the caller is not the executor");
            }

            var route = GuardRoutes.Match(request.Method, context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget);
            if (route.Pull is { } image && !settings.AllowsPull(image))
            {
                throw new GuardRefusal("the query's fromImage");
            }

            if (request.Headers.ContainsKey("X-Registry-Auth"))
            {
                throw new GuardRefusal("the header X-Registry-Auth");
            }

            using var forward = new HttpRequestMessage(new HttpMethod(request.Method), route.Target);
            forward.Content = await ContentAsync(context, route);
            await ForwardAsync(context, forward);
        }
        catch (GuardRefusal refusal)
        {
            logger.GuardRefused(request.Method, refusal.Field);
            await AnswerAsync(context, StatusCodes.Status403Forbidden, refusal.Message);
        }
        catch (HttpRequestException e)
        {
            logger.GuardUpstreamFailed(e.HttpRequestError.ToString());
            await AnswerAsync(context, StatusCodes.Status502BadGateway, "docker-guard cannot reach the socket proxy");
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The executor left.
        }
    }

    private async Task<HttpContent?> ContentAsync(HttpContext context, GuardRoute route)
    {
        if (route.Body == GuardBodyKind.Archive)
        {
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            {
                limit.MaxRequestBodySize = null;
            }

            var archive = new StreamContent(context.Request.Body);
            archive.Headers.ContentType = new MediaTypeHeaderValue("application/x-tar");
            archive.Headers.ContentLength = context.Request.ContentLength;
            return archive;
        }

        var bytes = await ReadAsync(context);
        if (route.Body == GuardBodyKind.None)
        {
            return bytes.Length == 0 ? null : throw new GuardRefusal("a body where none belongs");
        }

        using var document = Parse(bytes);
        var body = route.Body switch
        {
            GuardBodyKind.CreateContainer => GuardBodies.Container(document, route.Name!, settings.Runtime),
            GuardBodyKind.CreateNetwork => GuardBodies.Network(document),
            GuardBodyKind.Commit => GuardBodies.Commit(document, route.Name!),
            GuardBodyKind.Connect => await CheckedAsync(GuardBodies.Connect(document), context, sandboxToo: false),
            GuardBodyKind.Disconnect => await CheckedAsync(GuardBodies.Disconnect(document), context, sandboxToo: true),
            _ => throw new GuardRefusal("the body"),
        };
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, GuardJson.Default.JsonObject));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    internal static JsonDocument Parse(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            return JsonText.Parse(bytes, Strict);
        }
        catch (JsonException)
        {
            throw new GuardRefusal("the body is not valid JSON");
        }
    }

    private static async Task<byte[]> ReadAsync(HttpContext context)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                throw new GuardRefusal("the body's size");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Only the executor itself, which is the container that holds the caller's address, may join a network: a sandbox
    /// container gets its one network when it is made. With <paramref name="sandboxToo"/> a sandbox container counts too.
    /// </summary>
    private async Task<JsonObject> CheckedAsync((JsonObject Body, string Container) sent, HttpContext context, bool sandboxToo)
    {
        if (!(sandboxToo && GuardName.Container(sent.Container) is not null)
            && !await IsCallerAsync(sent.Container, context.Connection.RemoteIpAddress!, context.RequestAborted))
        {
            throw new GuardRefusal("Container");
        }

        return sent.Body;
    }

    private async Task<bool> IsCallerAsync(string container, IPAddress remote, CancellationToken ct)
    {
        using var response = await http.GetAsync(new Uri("/v1.44/containers/json", UriKind.Relative), ct);
        if (!response.IsSuccessStatusCode)
        {
            return false;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var running = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return IsAt(running.RootElement, container, remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote);
    }

    /// <summary>Whether <paramref name="container"/> (an ID of 12 characters or more, or a name) names exactly one running container and it holds <paramref name="address"/>.</summary>
    internal static bool IsAt(JsonElement running, string container, IPAddress address)
    {
        var named = running.EnumerateArray().Where(c =>
            (container.Length >= 12 && c.GetProperty("Id").GetString()!.StartsWith(container, StringComparison.Ordinal))
            || c.GetProperty("Names").EnumerateArray().Any(n => n.GetString() == "/" + container)).ToList();
        return named is [var only]
            && only.GetProperty("NetworkSettings").GetProperty("Networks").EnumerateObject().Any(n =>
                n.Value.TryGetProperty("IPAddress", out var ip) && ip.ValueKind == JsonValueKind.String
                && IPAddress.TryParse(ip.GetString(), out var held) && held.Equals(address));
    }

    private async Task ForwardAsync(HttpContext context, HttpRequestMessage forward)
    {
        using var answer = await http.SendAsync(forward, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        var response = context.Response;
        response.StatusCode = (int)answer.StatusCode;
        response.ContentType = answer.Content.Headers.ContentType?.ToString();
        response.ContentLength = answer.Content.Headers.ContentLength;
        await response.StartAsync(context.RequestAborted);
        await response.Body.FlushAsync(context.RequestAborted);

        // Each piece goes on as it comes: a build's log and a wait are read live.
        await using var body = await answer.Content.ReadAsStreamAsync(context.RequestAborted);
        var chunk = new byte[64 * 1024];
        int read;
        try
        {
            while ((read = await body.ReadAsync(chunk, context.RequestAborted)) > 0)
            {
                await response.Body.WriteAsync(chunk.AsMemory(0, read), context.RequestAborted);
                await response.Body.FlushAsync(context.RequestAborted);
            }
        }
        catch (IOException)
        {
            // Docker's half broke off: break ours too, so the executor never takes a cut answer for a whole one.
            context.Abort();
        }
    }

    private static async Task AnswerAsync(HttpContext context, int status, string message)
    {
        if (context.Response.HasStarted)
        {
            context.Abort();
            return;
        }

        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new GuardError(message), GuardJson.Default.GuardError, cancellationToken: context.RequestAborted);
    }
}
