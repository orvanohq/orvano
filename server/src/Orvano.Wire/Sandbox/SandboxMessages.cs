using System.Text.Json.Serialization;

namespace Orvano.Wire.Sandbox;

/// <summary>
/// The limits of one sandbox container (spec 0053). The executor checks each against its own bounds and answers
/// <c>422</c> <c>sandbox.limit_out_of_range</c> when one is outside them.
/// </summary>
/// <param name="MemoryMb">Memory and memory plus swap, in megabytes.</param>
/// <param name="Cpus">CPU share, such as <c>0.5</c> or <c>2</c>.</param>
/// <param name="TimeoutMs">How long one invocation may take, in milliseconds (1,000 to 300,000).</param>
/// <param name="Concurrency">How many containers one warm key may hold at once.</param>
public sealed record SandboxLimits(int MemoryMb, double Cpus, int TimeoutMs, int Concurrency);

/// <summary>The HTTP request an invocation forwards into the function's container.</summary>
/// <param name="Method">The HTTP method, such as <c>GET</c> or <c>POST</c>.</param>
/// <param name="Path">The path, starting with <c>/</c>.</param>
/// <param name="Query">The query string without its <c>?</c>, or null.</param>
/// <param name="Headers">Request headers; hop by hop headers are dropped by the executor.</param>
/// <param name="BodyBase64">The body as base64, or null for none.</param>
/// <remarks>It prints as a redacted record (spec 0060, AC-10): only its method.</remarks>
public sealed record SandboxHttpRequest(
    string Method,
    string Path,
    string? Query,
    IReadOnlyDictionary<string, string>? Headers,
    string? BodyBase64)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Method = ").Append(Method).Append(", [redacted]");
        return true;
    }
}

/// <summary>One call of a built function image (<c>POST /v1/sandbox/invocations</c>, spec 0053, AC-6).</summary>
/// <param name="ProjectId">The project, <c>prj_</c> ID text; the image must belong to it.</param>
/// <param name="ImageId">The <c>sha256:</c> image ID a build answered with.</param>
/// <param name="Key">The caller's warm key, such as a deployment ID: containers are reused only within one key.</param>
/// <param name="Limits">The container limits.</param>
/// <param name="Env">Environment variables for the function, or null.</param>
/// <param name="Request">The HTTP request to forward.</param>
/// <remarks>
/// It prints as a redacted record: <c>env</c> carries a project's secrets and <c>request</c> a caller's body and headers
/// (spec 0060, AC-10), so a log line or exception message built from it holds neither.
/// </remarks>
public sealed record SandboxInvocationRequest(
    string ProjectId,
    string ImageId,
    string Key,
    SandboxLimits Limits,
    IReadOnlyDictionary<string, string>? Env,
    SandboxHttpRequest Request)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("ProjectId = ").Append(ProjectId).Append(", ImageId = ").Append(ImageId).Append(", Key = ").Append(Key)
            .Append(", Limits = ").Append(Limits).Append(", Env = [redacted], Request = [redacted]");
        return true;
    }
}

/// <summary>How an invocation ended.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SandboxOutcome>))]
public enum SandboxOutcome
{
    /// <summary>The function answered, whatever its status.</summary>
    [JsonStringEnumMemberName("ok")]
    Ok,

    /// <summary>The invocation passed its timeout; the container was removed.</summary>
    [JsonStringEnumMemberName("timeout")]
    Timeout,

    /// <summary>The container ran out of memory and was removed.</summary>
    [JsonStringEnumMemberName("out_of_memory")]
    OutOfMemory,

    /// <summary>The container died or the connection failed; the container was removed.</summary>
    [JsonStringEnumMemberName("crashed")]
    Crashed,

    /// <summary>A new container did not become ready in time.</summary>
    [JsonStringEnumMemberName("start_failed")]
    StartFailed,

    /// <summary>The function's answer was larger than the body cap.</summary>
    [JsonStringEnumMemberName("response_too_large")]
    ResponseTooLarge,
}

/// <summary>The answer to an invocation.</summary>
/// <param name="Outcome">How it ended.</param>
/// <param name="Status">The function's HTTP status when <see cref="Outcome"/> is <c>ok</c>, else null.</param>
/// <param name="Headers">The function's response headers when it answered, else null: repeated values joined with <c>, </c>, except <c>Set-Cookie</c>'s, one per line (spec 0083).</param>
/// <param name="BodyBase64">The function's body as base64 when it answered, else null.</param>
/// <param name="DurationMs">How long the call took, cold start included.</param>
/// <param name="ColdStart">Whether a new container was started for this call.</param>
/// <param name="SandboxId">The container that served the call (<c>r-</c> and 12 hex characters).</param>
/// <param name="Logs">What the function wrote during this call, between its shim's markers (spec 0062, AC-12).</param>
/// <param name="LogsDropped">Lines past a cap, not in <paramref name="Logs"/>.</param>
/// <param name="LogsComplete">Both streams reached their end marker, or ended, with nothing dropped.</param>
public sealed record SandboxInvocationResult(
    SandboxOutcome Outcome,
    int? Status,
    IReadOnlyDictionary<string, string>? Headers,
    string? BodyBase64,
    long DurationMs,
    bool ColdStart,
    string SandboxId,
    IReadOnlyList<SandboxLogLine>? Logs = null,
    int LogsDropped = 0,
    bool LogsComplete = false);

/// <summary>One line a function wrote during a call (spec 0062, AC-12). Never logged by the executor or orvano.</summary>
/// <param name="At">Docker's timestamp of the line.</param>
/// <param name="Stream"><c>stdout</c> or <c>stderr</c>.</param>
/// <param name="Line">The line without its newline, at most <c>Executor:Sandbox:MaxLogLineBytes</c> of UTF-8.</param>
public sealed record SandboxLogLine(DateTimeOffset At, string Stream, string Line)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("At = ").Append(At.ToString("O", System.Globalization.CultureInfo.InvariantCulture)).Append(", Stream = ").Append(Stream).Append(", [redacted]");
        return true;
    }
}

/// <summary>
/// How a call's output is told apart (spec 0062, AC-12): the executor sends each call a fresh nonce in <see cref="Header"/>;
/// the runtime's shim removes it before any user code sees the request and writes <see cref="Start"/> and
/// <see cref="End"/> lines to stdout and to stderr around the handler.
/// </summary>
public static class SandboxCallMarkers
{
    /// <summary>The request header that carries the call's nonce, 32 lowercase hex characters.</summary>
    public const string Header = "Orvano-Sandbox-Call";

    /// <summary>The first character of a marker line, the record separator.</summary>
    public const char Lead = '\u001e';

    /// <summary>The line the shim writes before the handler runs.</summary>
    public static string Start(string nonce) => $"{Lead}orvano-call {nonce} start";

    /// <summary>The line the shim writes after the answer is written.</summary>
    public static string End(string nonce) => $"{Lead}orvano-call {nonce} end";
}

/// <summary>The <c>spec</c> part of a build (<c>POST /v1/sandbox/builds</c>, spec 0053, AC-5).</summary>
/// <param name="ProjectId">The project, <c>prj_</c> ID text.</param>
/// <param name="BuildId">1 to 64 characters of <c>[a-z0-9_]</c>; names the build container and the image tag.</param>
/// <param name="BaseImage">An exact reference from the executor's <c>Builds:BaseImages</c>.</param>
/// <param name="Command">The build command, run in <c>/workspace</c>.</param>
/// <param name="StartCommand">The command the built image runs.</param>
/// <param name="Limits">The build limits, or null for the executor's build defaults.</param>
public sealed record SandboxBuildRequest(
    string ProjectId,
    string BuildId,
    string BaseImage,
    IReadOnlyList<string> Command,
    IReadOnlyList<string> StartCommand,
    SandboxBuildLimits? Limits);

/// <summary>Build limits; each null field takes the executor's build default.</summary>
/// <param name="MemoryMb">Memory in megabytes.</param>
/// <param name="Cpus">CPU share.</param>
/// <param name="TimeoutMs">How long the build may take, in milliseconds.</param>
public sealed record SandboxBuildLimits(int? MemoryMb, double? Cpus, int? TimeoutMs);

/// <summary>
/// One line of a build's NDJSON answer: the <c>started</c> line once the build container runs (spec 0055, AC-16), then
/// log lines, then the one result line that ends it. A build that fails to start sends only its result.
/// </summary>
/// <param name="Type"><c>started</c>, <c>log</c> or <c>result</c>.</param>
/// <param name="Stream">For a log line: <c>stdout</c>, <c>stderr</c> or <c>system</c>.</param>
/// <param name="Line">For a log line: the text, without its line break.</param>
/// <param name="Status">For the result: <c>succeeded</c> or <c>failed</c>.</param>
/// <param name="Reason">For a failed result: <c>exit_code</c>, <c>timeout</c>, <c>out_of_memory</c>, <c>disk_limit</c> or <c>start_failed</c>.</param>
/// <param name="ExitCode">For a failed result with reason <c>exit_code</c>: the command's exit code.</param>
/// <param name="ImageId">For a succeeded result: the <c>sha256:</c> image ID.</param>
/// <param name="DurationMs">For the result: how long the build took.</param>
/// <param name="BaseImageId">For the result of a build that started: the <c>sha256:</c> ID of the base image it used (spec 0055, AC-12).</param>
public sealed record SandboxBuildLine(
    string Type,
    string? Stream = null,
    string? Line = null,
    string? Status = null,
    string? Reason = null,
    long? ExitCode = null,
    string? ImageId = null,
    long? DurationMs = null,
    string? BaseImageId = null)
{
    /// <summary>The type of the line that says the build container started.</summary>
    public const string StartedType = "started";

    /// <summary>Whether this is the result line.</summary>
    [JsonIgnore]
    public bool IsResult => Type == "result";

    /// <summary>Whether this is the <c>started</c> line.</summary>
    [JsonIgnore]
    public bool IsStarted => Type == StartedType;
}

/// <summary>
/// A build's run image as the executor holds it (<c>GET /v1/sandbox/images/{project_id}/{build_id}</c>, spec 0092, AC-18):
/// the image the executor's own naming gives that project and build, labeled as this instance's run image of that project.
/// </summary>
/// <param name="ImageId">The image's <c>sha256:</c> ID.</param>
public sealed record SandboxImage(string ImageId);

/// <summary>What the executor knows about Docker and its own containers (<c>GET /v1/sandbox/status</c>).</summary>
/// <param name="Docker">Docker through docker-guard and the socket proxy.</param>
/// <param name="Runtime">The configured container runtime.</param>
/// <param name="WarmContainers">Run containers waiting for a call.</param>
/// <param name="BusyContainers">Run containers serving a call or starting.</param>
/// <param name="Networks">Project networks the executor has joined.</param>
/// <param name="BuildsRunning">Builds running now.</param>
public sealed record SandboxStatus(
    SandboxDockerStatus Docker,
    SandboxRuntimeStatus Runtime,
    int WarmContainers,
    int BusyContainers,
    int Networks,
    int BuildsRunning)
{
    /// <summary>Whether builds and invocations can run: Docker reachable and supported, the runtime available.</summary>
    [JsonIgnore]
    public bool Ready => Docker.Reachable && Docker.Supported && Runtime.Available;
}

/// <summary>Docker as the executor sees it.</summary>
/// <param name="Reachable">Whether Docker answered through docker-guard and the socket proxy.</param>
/// <param name="Supported">Whether the engine is 25.0.5 or newer.</param>
/// <param name="EngineVersion">The engine version, or null when not reachable.</param>
/// <param name="ApiVersion">The engine's newest API version, or null.</param>
public sealed record SandboxDockerStatus(bool Reachable, bool Supported, string? EngineVersion, string? ApiVersion);

/// <summary>The configured runtime and whether Docker has it.</summary>
/// <param name="Name">The runtime name, such as <c>runc</c> or <c>runsc</c>.</param>
/// <param name="Available">Whether Docker lists it.</param>
public sealed record SandboxRuntimeStatus(string Name, bool Available);
