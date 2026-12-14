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

    /// <summary>Removes one function image and any container running it.</summary>
    Task DeleteImageAsync(string projectId, string buildId, CancellationToken cancellationToken);

    /// <summary>Removes every container, image and network of a project.</summary>
    Task ForgetProjectAsync(string projectId, CancellationToken cancellationToken);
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

    public async Task DeleteImageAsync(string projectId, string buildId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Delete,
            $"v1/sandbox/images/{Uri.EscapeDataString(projectId)}/{Uri.EscapeDataString(buildId)}", null, cancellationToken);
        await EnsureAsync(response, cancellationToken);
    }

    public async Task ForgetProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"v1/sandbox/projects/{Uri.EscapeDataString(projectId)}", null, cancellationToken);
        await EnsureAsync(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Value.Token);
        try
        {
            return await http.SendAsync(request, completion, cancellationToken);
        }
        catch (HttpRequestException e)
        {
            throw new ExecutorUnavailableException("The executor could not be reached.", e);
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
