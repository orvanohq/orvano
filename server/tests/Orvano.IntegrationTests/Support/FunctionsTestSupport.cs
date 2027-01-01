using System.Collections.Concurrent;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Executor;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>One build the fake executor was asked for: what it got, and the calls back into Orvano.</summary>
internal sealed class FakeBuild(SandboxBuildRequest spec, byte[] source, Func<Task>? onStarted, Func<SandboxBuildLine, Task>? onLog, CancellationToken cancellationToken)
{
    public SandboxBuildRequest Spec { get; } = spec;

    public byte[] Source { get; } = source;

    public CancellationToken Token { get; } = cancellationToken;

    public Task StartAsync() => onStarted?.Invoke() ?? Task.CompletedTask;

    public Task LogAsync(string text, string stream = "stdout") => onLog?.Invoke(new SandboxBuildLine("log", stream, text)) ?? Task.CompletedTask;

    /// <summary>The entries of the source tar the executor got, as <c>type path</c>.</summary>
    public List<string> Entries()
    {
        using var reader = new TarReader(new MemoryStream(Source));
        var entries = new List<string>();
        while (reader.GetNextEntry() is { } entry)
        {
            entries.Add($"{(entry.EntryType == TarEntryType.Directory ? "d" : "f")} {entry.Name}");
        }

        return entries;
    }

    /// <summary>The text of one file in the source tar.</summary>
    public string FileText(string name)
    {
        using var reader = new TarReader(new MemoryStream(Source));
        while (reader.GetNextEntry() is { } entry)
        {
            if (entry.Name == name && entry.DataStream is { } data)
            {
                using var text = new StreamReader(data, Encoding.UTF8);
                return text.ReadToEnd();
            }
        }

        throw new InvalidOperationException($"No {name} in the source.");
    }
}

/// <summary>An executor that runs no container: each build runs <see cref="Behavior"/>, and every call is recorded (spec 0055).</summary>
internal sealed class FakeExecutor : IExecutorClient
{
    public Func<FakeBuild, Task<SandboxBuildLine>> Behavior { get; set; } = Succeeds();

    public ConcurrentQueue<FakeBuild> Builds { get; } = new();

    public ConcurrentQueue<string> DeletedImages { get; } = new();

    public ConcurrentQueue<string> ForgottenProjects { get; } = new();

    /// <summary>When set, image deletions throw this.</summary>
    public Exception? DeleteFailure { get; set; }

    public static SandboxBuildLine Succeeded(string image = "sha256:built", string baseImage = "sha256:base") =>
        new("result", Status: "succeeded", ImageId: image, DurationMs: 1200, BaseImageId: baseImage);

    public static SandboxBuildLine Failed(string reason, long? exitCode = null) =>
        new("result", Status: "failed", Reason: reason, ExitCode: exitCode, DurationMs: 900, BaseImageId: "sha256:base");

    /// <summary>Starts, logs two lines and succeeds.</summary>
    public static Func<FakeBuild, Task<SandboxBuildLine>> Succeeds() => async build =>
    {
        await build.StartAsync();
        await build.LogAsync("installing");
        await build.LogAsync("a warning", "stderr");
        return Succeeded();
    };

    /// <summary>Refuses before it starts, with the executor's problem <paramref name="error"/>.</summary>
    public static Func<FakeBuild, Task<SandboxBuildLine>> Refuses(ErrorDefinition error) => _ =>
        throw new ExecutorProblemException(new Problem("https://orvano.dev/errors/" + error.Code, error.Title, error.Status, error.Code, "refused", "", "", RequestId.New(), null));

    /// <summary>A ready executor: Docker 27.3.1 reachable and supported, runtime runc (spec 0091's runner check).</summary>
    public static SandboxStatus ReadyStatus { get; } = new(new SandboxDockerStatus(true, true, "27.3.1", "1.47"), new SandboxRuntimeStatus("runc", true), 0, 0, 0, 0);

    /// <summary>What <see cref="GetStatusAsync"/> answers; null makes it fail as an unreachable executor would.</summary>
    public SandboxStatus? Status { get; set; } = ReadyStatus;

    public Task<SandboxStatus> GetStatusAsync(CancellationToken cancellationToken) =>
        Status is { } status ? Task.FromResult(status) : throw new HttpRequestException("The fake executor is unreachable.");

    public async Task<SandboxBuildLine> BuildAsync(SandboxBuildRequest spec, Stream sourceTar, Func<Task>? onStarted, Func<SandboxBuildLine, Task>? onLog,
        CancellationToken cancellationToken)
    {
        using var copy = new MemoryStream();
        await sourceTar.CopyToAsync(copy, cancellationToken);
        var build = new FakeBuild(spec, copy.ToArray(), onStarted, onLog, cancellationToken);
        Builds.Enqueue(build);
        return await Behavior(build);
    }

    /// <summary>Every invocation request sent, in order (spec 0060).</summary>
    public ConcurrentQueue<SandboxInvocationRequest> Invocations { get; } = new();

    /// <summary>What an invocation answers; by default <c>ok</c> with status 200.</summary>
    public Func<SandboxInvocationRequest, Task<SandboxInvocationResult>> InvokeBehavior { get; set; } = _ =>
        Task.FromResult(new SandboxInvocationResult(SandboxOutcome.Ok, 200, null, null, 12, true, "sbx_fake"));

    public Task<SandboxInvocationResult> InvokeAsync(SandboxInvocationRequest request, CancellationToken cancellationToken)
    {
        Invocations.Enqueue(request);
        return InvokeBehavior(request);
    }

    /// <summary>Every site request sent, in order, with the body it carried (spec 0082).</summary>
    public ConcurrentQueue<(SandboxSiteRequest Request, byte[] Body)> SiteRequests { get; } = new();

    /// <summary>What a site request answers; by default <c>200</c> <c>text/html</c> <c>ssr</c>.</summary>
    public Func<SandboxSiteRequest, byte[], Task<(SandboxSiteHead Head, byte[] Body)>> SiteBehavior { get; set; } = (_, _) =>
        Task.FromResult((new SandboxSiteHead(200, [new SandboxHeader("Content-Type", "text/html; charset=utf-8")], true, "r-0123456789ab"),
            "ssr"u8.ToArray()));

    /// <summary>What the next drains answer, in order; then nothing.</summary>
    public ConcurrentQueue<SandboxSiteLogs> SiteLogs { get; } = new();

    public async Task<ExecutorSiteAnswer> SiteRequestAsync(SandboxSiteRequest request, Stream? body, long? bodyLength, CancellationToken cancellationToken)
    {
        using var copy = new MemoryStream();
        if (body is not null)
        {
            await body.CopyToAsync(copy, cancellationToken);
        }

        SiteRequests.Enqueue((request, copy.ToArray()));
        var (head, answer) = await SiteBehavior(request, copy.ToArray());
        var stream = new MemoryStream(answer);
        return new ExecutorSiteAnswer(head, stream, stream);
    }

    /// <summary>Failures the next site log drains throw, in order (spec 0082); a drain with none left answers <see cref="SiteLogs"/>.</summary>
    public ConcurrentQueue<Exception> SiteLogFailures { get; } = new();

    private int _siteLogDrains;

    /// <summary>How many site log drains were asked for, failed ones included.</summary>
    public int SiteLogDrains => Volatile.Read(ref _siteLogDrains);

    public Task<SandboxSiteLogs> DrainSiteLogsAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _siteLogDrains);
        return SiteLogFailures.TryDequeue(out var failure)
            ? Task.FromException<SandboxSiteLogs>(failure)
            : Task.FromResult(SiteLogs.TryDequeue(out var logs) ? logs : new SandboxSiteLogs([], []));
    }

    public Task DeleteImageAsync(string projectId, string buildId, CancellationToken cancellationToken)
    {
        if (DeleteFailure is { } failure)
        {
            throw failure;
        }

        DeletedImages.Enqueue(buildId);
        return Task.CompletedTask;
    }

    public Task ForgetProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        ForgottenProjects.Enqueue(projectId);
        return Task.CompletedTask;
    }

    /// <summary>The build or deployment IDs whose run image the executor no longer has (spec 0092, AC-18); every other image exists.</summary>
    public ConcurrentDictionary<string, bool> MissingImages { get; } = new(StringComparer.Ordinal);

    /// <summary>What every image check throws, when set.</summary>
    public Exception? ImageCheckFailure { get; set; }

    /// <summary>Every image check asked for, as the build or deployment ID, in order.</summary>
    public ConcurrentQueue<string> ImageChecks { get; } = new();

    public Task<string?> FindImageAsync(string projectId, string buildId, CancellationToken cancellationToken)
    {
        ImageChecks.Enqueue(buildId);
        if (ImageCheckFailure is { } failure)
        {
            throw failure;
        }

        return Task.FromResult(MissingImages.ContainsKey(buildId) ? null : "sha256:built");
    }
}

/// <summary>Helpers for the function and build tests (spec 0055).</summary>
internal static class FunctionsTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A host with <paramref name="executor"/> in place of the real client.</summary>
    public static async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartWithFunctionsAsync(PostgresFixture postgres, FakeExecutor executor,
        IReadOnlyDictionary<string, string>? more = null) =>
        await StartAsync(postgres, Cancel, more, services => services.Replace(ServiceDescriptor.Singleton<IExecutorClient>(executor)));

    /// <summary>A function request (<c>/v1/functions...</c>) as a console session in a project.</summary>
    public static HttpRequestMessage Fn(HttpMethod method, string path, TestSession session, string project, object? json = null, HttpContent? content = null)
    {
        var request = InProject(method, "/v1/functions" + path, session, project, json);
        if (content is not null)
        {
            request.Content = content;
        }

        return request;
    }

    /// <summary>Creates a function and answers its body.</summary>
    public static async Task<JsonElement> CreateFunctionAsync(this HttpClient client, TestSession session, string project, string name = "hello", string runtime = "node22") =>
        await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "", session, project, new { name, runtime }), Cancel), HttpStatusCode.Created, Cancel);

    /// <summary>The multipart body of a build upload: one part named <paramref name="part"/>.</summary>
    public static MultipartFormDataContent SourceForm(byte[] archive, string part = "source", string fileName = "source.zip")
    {
        var form = new MultipartFormDataContent("orvano-build-boundary");
        var file = new ByteArrayContent(archive);
        file.Headers.TryAddWithoutValidation("Content-Type", "application/octet-stream");
        form.Add(file, part, fileName);
        return form;
    }

    /// <summary>Uploads a source and answers the queued build.</summary>
    public static async Task<JsonElement> UploadBuildAsync(this HttpClient client, TestSession session, string project, byte[] archive, string function = "hello") =>
        await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, $"/{function}/builds", session, project, content: SourceForm(archive)), Cancel), HttpStatusCode.Created, Cancel);

    /// <summary>A zip of the given files (path to text); a path ending in <c>/</c> is a folder.</summary>
    public static byte[] Zip(params (string Path, string Text)[] files)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in files)
            {
                var entry = zip.CreateEntry(path, CompressionLevel.Fastest);
                if (!path.EndsWith('/'))
                {
                    using var stream = entry.Open();
                    stream.Write(Encoding.UTF8.GetBytes(text));
                }
            }
        }

        return output.ToArray();
    }

    /// <summary>A gzipped tar of the given entries.</summary>
    public static byte[] TarGz(params TarEntry[] entries)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var entry in entries)
            {
                tar.WriteEntry(entry);
            }
        }

        return output.ToArray();
    }

    /// <summary>A regular tar file entry with text.</summary>
    public static PaxTarEntry TarFile(string name, string text) =>
        new(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) };

    /// <summary>A small Node function: <c>hello/package.json</c> and <c>hello/index.js</c> in one top folder.</summary>
    public static byte[] NodeSource() => Zip(("hello/package.json", """{"name":"hello"}"""), ("hello/index.js", "export default () => 'hi';"));

    /// <summary>Runs the due jobs once (the build job among them).</summary>
    public static Task RunBuildsAsync(this OrvanoAppFactory host) => host.Jobs().RunJobsOnceAsync(Cancel);

    /// <summary>Reads a build's log through the API.</summary>
    public static async Task<JsonElement> LogsAsync(this HttpClient client, TestSession session, string project, string build, string query = "", string function = "hello") =>
        await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, $"/{function}/builds/{build}/logs{query}", session, project), Cancel), HttpStatusCode.OK, Cancel);

    /// <summary>Reads a build through the API.</summary>
    public static async Task<JsonElement> BuildAsync(this HttpClient client, TestSession session, string project, string build, string function = "hello") =>
        await JsonAsync(await client.SendAsync(Fn(HttpMethod.Get, $"/{function}/builds/{build}", session, project), Cancel), HttpStatusCode.OK, Cancel);

    /// <summary>The function events of a project as <c>type</c>, in order.</summary>
    public static Task<List<string>> FunctionOutboxAsync(string owner, string project) =>
        ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE project_id = $1 AND (type LIKE 'function%' OR type LIKE 'secret.%') ORDER BY seq",
            Cancel, ProjectId.Parse(project, null).Value);

    /// <summary>
    /// The function audit rows of a project as <c>action target_type</c>, in write order. Rows of one transaction share
    /// <c>occurred_at</c> and the audit table has no insert sequence (its <c>id</c> is not monotonic), so ties take the order
    /// of their events: relayed ones by <c>core.events.position</c>, then the rest by <c>core.outbox_events.seq</c>, since the
    /// relay moves events in <c>seq</c> order.
    /// </summary>
    public static Task<List<string>> FunctionAuditAsync(string owner, string project) =>
        ColumnAsync(owner, """
            SELECT a.action || ' ' || a.target_type FROM core.audit_events a
            WHERE a.project_id = $1 AND (a.action LIKE 'function%' OR a.action LIKE 'secret.%')
            ORDER BY a.occurred_at,
              (SELECT min(e.position) FROM core.events e WHERE e.project_id = a.project_id AND e.type = a.action AND e.occurred_at = a.occurred_at) NULLS LAST,
              (SELECT min(o.seq) FROM core.outbox_events o WHERE o.project_id = a.project_id AND o.type = a.action AND o.occurred_at = a.occurred_at) NULLS LAST,
              a.id
            """,
            Cancel, ProjectId.Parse(project, null).Value);

    /// <summary>The payloads of a project's events of one type, in order.</summary>
    public static async Task<List<JsonElement>> FunctionPayloadsAsync(string owner, string project, string type) =>
        [.. (await ColumnAsync(owner, "SELECT payload::text FROM core.outbox_events WHERE project_id = $1 AND type = $2 ORDER BY seq",
            Cancel, ProjectId.Parse(project, null).Value, type)).Select(text => JsonDocument.Parse(text).RootElement.Clone())];

    /// <summary>The kinds of the queued jobs of a project.</summary>
    public static Task<List<string>> FunctionJobsAsync(string owner, string project) =>
        ColumnAsync(owner, "SELECT kind FROM core.jobs WHERE project_id = $1 AND kind LIKE 'functions.%' ORDER BY created_at, id",
            Cancel, ProjectId.Parse(project, null).Value);

    /// <summary>The source files under the host's functions folder, relative to it.</summary>
    public static List<string> SourceFiles(this OrvanoAppFactory host)
    {
        var projects = Path.Combine(host.FunctionsRoot, "projects");
        return Directory.Exists(projects)
            ? [.. Directory.EnumerateFiles(projects, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(host.FunctionsRoot, f)).Order(StringComparer.Ordinal)]
            : [];
    }
}
