using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Formats.Tar;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using Orvano.Executor.Docker;
using Orvano.Executor.Sandbox;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>
/// The executor's own invokers, builds, pool, networks and reaper over a Docker that only keeps names, so a test can steer
/// what a container's start and answers do and then look at which containers, networks and images are left.
/// </summary>
internal sealed class FakeSandbox : IDisposable
{
    public const string Project = "prj_01jd8yq2r3s4t5v6w7x8y9z0ab";
    public const string SiteKey = "sdp_01jd8yq2r3s4t5v6w7x8y9z0ab:production";
    public const string BaseImage = "node:22-alpine";
    public static readonly string Image = "sha256:" + new string('a', 64);

    private readonly Meters _meters = new();
    private readonly HttpClient _dockerHttp;
    private readonly Clients _clients;
    private readonly DockerGate _gate;
    private readonly StartupCleanup _cleanup;
    private readonly SandboxReaper _reaper;

    /// <param name="functions">Answers the readiness checks and the function calls (<see cref="RunInvoker.ClientName"/>).</param>
    /// <param name="sites">Answers the site requests (<see cref="SiteInvoker.ClientName"/>).</param>
    /// <param name="change">Changes to the settings.</param>
    public FakeSandbox(HttpMessageHandler functions, HttpMessageHandler? sites = null, Action<ExecutorSettings>? change = null)
    {
        var options = Settings.Options(s =>
        {
            s.Sandbox.SelfContainer = "executor";
            s.Builds.BaseImages = BaseImage;
            s.Sandbox.LogSettleTimeout = TimeSpan.FromMilliseconds(50);
            change?.Invoke(s);
        });
        var naming = new Naming(options);
        var time = TimeProvider.System;
        _dockerHttp = new HttpClient(Docker) { BaseAddress = new Uri("http://docker"), Timeout = Timeout.InfiniteTimeSpan };
        _clients = new Clients(functions, sites ?? functions);
        var docker = new DockerClient(_dockerHttp, options);
        var policy = new SandboxPolicy(options, naming);
        var siteLogs = new SiteLogBuffer(options, time, naming);
        var death = new ContainerDeath(docker, time);
        _gate = new DockerGate(docker, options, time, NullLogger<DockerGate>.Instance);
        _cleanup = new StartupCleanup(docker, naming, NullLogger<StartupCleanup>.Instance);
        Networks = new ProjectNetworks(docker, policy, naming, new AddressMap(), options, time, NullLogger<ProjectNetworks>.Instance);
        Containers = new SandboxContainers(docker, Networks, siteLogs, NullLogger<SandboxContainers>.Instance);
        Pool = new RunPool(options, naming, time);
        var metrics = new ExecutorMetrics(_meters, Pool);
        Runs = new RunInvoker(docker, _gate, _cleanup, Pool, Networks, policy, Containers, death, naming, _clients, options, metrics,
            NullLogger<RunInvoker>.Instance);
        Sites = new SiteInvoker(docker, _gate, _cleanup, Pool, Runs, Containers, death, siteLogs, naming, _clients, options, metrics, time,
            NullLogger<SiteInvoker>.Instance);
        Builds = new BuildRunner(docker, _gate, _cleanup, Networks, policy, Containers, naming,
            new BuildDiskQuota(docker, options, NullLogger<BuildDiskQuota>.Instance), options, time, metrics, NullLogger<BuildRunner>.Instance);
        Purges = new Purger(docker, _gate, Pool, Builds, Networks, Containers, naming, NullLogger<Purger>.Instance);
        _reaper = new SandboxReaper(Pool, Networks, Containers, _cleanup, options, NullLogger<SandboxReaper>.Instance);
    }

    public DockerNames Docker { get; } = new();

    public RunPool Pool { get; }

    public SandboxContainers Containers { get; }

    public RunInvoker Runs { get; }

    public SiteInvoker Sites { get; }

    public ProjectNetworks Networks { get; }

    public BuildRunner Builds { get; }

    public Purger Purges { get; }

    /// <summary>One function call.</summary>
    public async Task<SandboxInvocationResult> InvokeAsync(CancellationToken ct)
    {
        await _cleanup.StartAsync(ct);
        return await Runs.InvokeAsync(new SandboxInvocationRequest(Project, Image, "dep_1", new SandboxLimits(128, 0.5, 5000, 2), null,
            new SandboxHttpRequest("GET", "/", null, null, null)), ct);
    }

    /// <summary>One site request; <paramref name="greeting"/> is the instance's environment, so another value is another warm key.</summary>
    public async Task<HttpContext> SiteAsync(CancellationToken ct, string greeting = "hi", int timeoutMs = 5000, int maxDurationMs = 60_000, Stream? output = null)
    {
        await _cleanup.StartAsync(ct);
        var spec = JsonSerializer.SerializeToUtf8Bytes(
            new SandboxSiteRequest(Project, Image, SiteKey, new SandboxSiteLimits(128, 0.5, timeoutMs, maxDurationMs, 1, 8, 1024),
                new Dictionary<string, string> { ["GREETING"] = greeting }, new SandboxSiteHttp("GET", "/", null, "shop.sites.test", [])),
            SandboxJsonContext.Default.SandboxSiteRequest);
        var context = new DefaultHttpContext { RequestAborted = ct };
        context.Request.Headers[SandboxSiteRequests.SpecHeader] = Convert.ToBase64String(spec).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        context.Response.Body = output ?? new MemoryStream();
        await Sites.HandleAsync(context);
        return context;
    }

    /// <summary>One build of an empty source; its NDJSON lines go to <paramref name="output"/>.</summary>
    public async Task BuildAsync(Stream output, CancellationToken ct, int timeoutMs = 60_000)
    {
        await _cleanup.StartAsync(ct);
        using var source = new MemoryStream();
        await using (var tar = new TarWriter(source, leaveOpen: true))
        {
            await tar.WriteEntryAsync(new UstarTarEntry(TarEntryType.Directory, "src/"), ct);
        }

        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(
            new SandboxBuildRequest(Project, "bld_1", BaseImage, ["build"], ["start"], new SandboxBuildLimits(null, null, timeoutMs)),
            SandboxJsonContext.Default.SandboxBuildRequest)), "spec");
        form.Add(new ByteArrayContent(source.ToArray()), "source", "source.tar");
        var context = new DefaultHttpContext { RequestAborted = ct };
        context.Request.ContentType = form.Headers.ContentType!.ToString();
        context.Request.Body = await form.ReadAsStreamAsync(ct);
        context.Response.Body = output;
        await Builds.RunAsync(context);
    }

    /// <summary>Takes the project's containers out and removes them, as deleting the project does (<see cref="Purger"/>).</summary>
    public async Task PurgeAsync()
    {
        foreach (var container in Pool.TakeAll(c => c.ProjectId == Project))
        {
            await Containers.RemoveAsync(container, "purged");
        }
    }

    public Task ReapAsync(CancellationToken ct) => _reaper.ReapOnceAsync(ct);

    public void Dispose()
    {
        _reaper.Dispose();
        _cleanup.Dispose();
        Networks.Dispose();
        _gate.Dispose();
        _clients.Dispose();
        _dockerHttp.Dispose();
        _meters.Dispose();
    }

    /// <summary>A Docker that keeps the names of the containers, networks and images it made and removed.</summary>
    public sealed class DockerNames : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, FakeContainer> _containers = new();
        private readonly ConcurrentDictionary<string, string> _networks = new();
        private readonly ConcurrentDictionary<string, bool> _images = new();

        /// <summary>The containers that exist now.</summary>
        public IReadOnlyCollection<string> Running => [.. _containers.Keys];

        /// <summary>The networks that exist now.</summary>
        public IReadOnlyCollection<string> Networks => [.. _networks.Keys];

        /// <summary>The images builds committed, by <c>repo:tag</c>.</summary>
        public IReadOnlyCollection<string> Images => [.. _images.Keys];

        /// <summary>The networks the executor is on.</summary>
        public ConcurrentDictionary<string, bool> Joined { get; } = new();

        /// <summary>Runs before a container is created, while it does not exist yet.</summary>
        public Func<Task>? BeforeCreate { get; set; }

        /// <summary>What a create answers, when it is not Docker's own shape.</summary>
        public string? CreateAnswer { get; set; }

        /// <summary>
        /// Sees every request first, as its method and its path without the version (<c>DELETE /containers/x</c>): an answer
        /// other than null is what Docker answers, and the request changes nothing.
        /// </summary>
        public Func<string, CancellationToken, Task<HttpResponseMessage?>>? Intercept { get; set; }

        /// <summary>What a container's log holds, in Docker's frames; the log ends when the container stops.</summary>
        public byte[] Log { get; set; } = [];

        /// <summary>Ends a container's process.</summary>
        public void Exit(string name, long code) => _containers[name].Exit.TrySetResult(code);

        /// <summary>An answer of Docker's own failure.</summary>
        public static HttpResponseMessage Failed() => Json("""{"message":"Docker had a bad moment"}""", HttpStatusCode.InternalServerError);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath["/v1.44".Length..];
            if (Intercept is { } intercept && await intercept(request.Method.Method + " " + path, cancellationToken) is { } answer)
            {
                return answer;
            }

            var query = new QueryCollection(QueryHelpers.ParseQuery(request.RequestUri.Query));
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return (request.Method.Method, parts[0]) switch
            {
                ("GET", "version") => Json("""{"Version":"29.0.0","ApiVersion":"1.51","MinAPIVersion":"1.24"}"""),
                ("GET", "info") => Json("""{"Runtimes":{"runc":{"path":"runc"}}}"""),
                (_, "images") => OnImage(request.Method, path["/images/".Length..]),
                ("POST", "commit") => Commit(query["repo"] + ":" + query["tag"]),
                (_, "networks") => await OnNetworkAsync(request, parts, cancellationToken),
                _ => await OnContainerAsync(request.Method, parts, query["name"].ToString(), cancellationToken),
            };
        }

        private HttpResponseMessage OnImage(HttpMethod method, string name)
        {
            if (method == HttpMethod.Delete)
            {
                return _images.TryRemove(name, out _) ? Json("[]") : Missing("image");
            }

            if (name == "json")
            {
                return Json("[" + string.Join(',', _images.Keys.Select(i => "{\"Id\":\"sha256:b\",\"RepoTags\":[\"" + i + "\"]}")) + "]");
            }

            name = name[..^"/json".Length];
            if (name.StartsWith("orvano-sb-img/", StringComparison.Ordinal) && !_images.ContainsKey(name))
            {
                return Missing("image");
            }

            return Json("{\"Id\":\"" + Image + "\",\"Config\":{\"Cmd\":[\"run\"],\"Labels\":{\"orvano.sandbox\":\"image\",\"orvano.instance\":\"unit\",\"orvano.project\":\""
                + Project + "\"}}}");
        }

        private HttpResponseMessage Commit(string image)
        {
            _images[image] = true;
            return Json("""{"Id":"sha256:b"}""", HttpStatusCode.Created);
        }

        private async Task<HttpResponseMessage> OnNetworkAsync(HttpRequestMessage request, string[] parts, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                return Json("[" + string.Join(',', _networks.Select(n => "{\"Name\":\"" + n.Key + "\",\"IPAM\":{\"Driver\":\"default\",\"Config\":[{\"Subnet\":\"" + n.Value + "\"}]}}")) + "]");
            }

            if (request.Method == HttpMethod.Delete)
            {
                return _networks.TryRemove(parts[1], out _) ? new HttpResponseMessage(HttpStatusCode.NoContent) : Missing("network");
            }

            if (parts[1] == "create")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                _networks[body.RootElement.GetProperty("Name").GetString()!] =
                    body.RootElement.GetProperty("IPAM").GetProperty("Config")[0].GetProperty("Subnet").GetString()!;
                return Json("{}", HttpStatusCode.Created);
            }

            if (!_networks.ContainsKey(parts[1]))
            {
                return Missing("network");
            }

            if (parts[2] == "connect")
            {
                Joined[parts[1]] = true;
            }
            else
            {
                Joined.TryRemove(parts[1], out _);
            }

            return Json("{}");
        }

        private async Task<HttpResponseMessage> OnContainerAsync(HttpMethod method, string[] parts, string created, CancellationToken ct)
        {
            if (method == HttpMethod.Get && parts[1] == "json")
            {
                return Json("[]");
            }

            if (parts[1] == "create")
            {
                if (BeforeCreate is { } before)
                {
                    await before();
                }

                _containers[created] = new FakeContainer();
                return Json(CreateAnswer ?? """{"Id":"c1","Warnings":[]}""", HttpStatusCode.Created);
            }

            if (!_containers.TryGetValue(parts[1], out var container))
            {
                return Missing("container");
            }

            if (method == HttpMethod.Delete)
            {
                _containers.TryRemove(parts[1], out _);
                container.Exit.TrySetResult(137);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            switch (parts[2])
            {
                case "logs":
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new ContainerLog(Log, container.Exit.Task)) };
                case "wait":
                    return Json("{\"StatusCode\":" + await container.Exit.Task.WaitAsync(ct) + "}");
                case "kill":
                    container.Exit.TrySetResult(137);
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case "json":
                    return container.Exit.Task is { IsCompletedSuccessfully: true, Result: var code }
                        ? Json("{\"State\":{\"Status\":\"exited\",\"Running\":false,\"OOMKilled\":false,\"ExitCode\":" + code + ",\"Pid\":0}}")
                        : Json("""{"State":{"Status":"running","Running":true,"OOMKilled":false,"ExitCode":0,"Pid":1}}""");
                default:
                    return Json("{}");
            }
        }

        private static HttpResponseMessage Missing(string what) => Json("{\"message\":\"No such " + what + "\"}", HttpStatusCode.NotFound);

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        private sealed class FakeContainer
        {
            public TaskCompletionSource<long> Exit { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    /// <summary>The log of a container: what it wrote, then nothing until the container stops.</summary>
    private sealed class ContainerLog(byte[] written, Task stopped) : MemoryStream(written)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                await stopped.WaitAsync(cancellationToken);
            }

            return read;
        }
    }

    private sealed class Clients(HttpMessageHandler functions, HttpMessageHandler sites) : IHttpClientFactory, IDisposable
    {
        public HttpClient CreateClient(string name) =>
            new(name == SiteInvoker.ClientName ? sites : functions, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

        public void Dispose()
        {
            functions.Dispose();
            sites.Dispose();
        }
    }

    private sealed class Meters : IMeterFactory
    {
        private readonly List<Meter> _made = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options);
            _made.Add(meter);
            return meter;
        }

        public void Dispose() => _made.ForEach(m => m.Dispose());
    }
}

/// <summary>A container's HTTP side as a function: <c>200</c> to the readiness check, <paramref name="answer"/> to all else.</summary>
internal sealed class FakeApp(Func<CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        request.RequestUri!.AbsolutePath == "/_orvano/ready"
            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))
            : answer(cancellationToken);

    /// <summary>An app that answers every request with <c>hello</c>.</summary>
    public static FakeApp Hello() => new(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("hello") }));
}
