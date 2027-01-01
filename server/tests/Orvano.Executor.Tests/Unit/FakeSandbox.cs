using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Orvano.Executor.Docker;
using Orvano.Executor.Sandbox;
using Orvano.Wire.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>
/// The executor's own invokers, pool, networks and reaper over a Docker that only keeps names, so a test can steer what
/// a container's start and answers do and then look at which containers are left.
/// </summary>
internal sealed class FakeSandbox : IDisposable
{
    public const string Project = "prj_01jd8yq2r3s4t5v6w7x8y9z0ab";
    public const string SiteKey = "sdp_01jd8yq2r3s4t5v6w7x8y9z0ab:production";
    public static readonly string Image = "sha256:" + new string('a', 64);

    private readonly Meters _meters = new();
    private readonly HttpClient _dockerHttp;
    private readonly Clients _clients;
    private readonly ProjectNetworks _networks;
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
        _networks = new ProjectNetworks(docker, policy, naming, new AddressMap(), options, time, NullLogger<ProjectNetworks>.Instance);
        Containers = new SandboxContainers(docker, _networks, siteLogs, NullLogger<SandboxContainers>.Instance);
        Pool = new RunPool(options, naming, time);
        var metrics = new ExecutorMetrics(_meters, Pool);
        Runs = new RunInvoker(docker, _gate, _cleanup, Pool, _networks, policy, Containers, death, naming, _clients, options, metrics,
            NullLogger<RunInvoker>.Instance);
        Sites = new SiteInvoker(docker, _gate, _cleanup, Pool, Runs, Containers, death, siteLogs, naming, _clients, options, metrics, time,
            NullLogger<SiteInvoker>.Instance);
        _reaper = new SandboxReaper(Pool, _networks, Containers, _cleanup, options, NullLogger<SandboxReaper>.Instance);
    }

    public DockerNames Docker { get; } = new();

    public RunPool Pool { get; }

    public SandboxContainers Containers { get; }

    public RunInvoker Runs { get; }

    public SiteInvoker Sites { get; }

    /// <summary>One function call.</summary>
    public async Task<SandboxInvocationResult> InvokeAsync(CancellationToken ct)
    {
        await _cleanup.StartAsync(ct);
        return await Runs.InvokeAsync(new SandboxInvocationRequest(Project, Image, "dep_1", new SandboxLimits(128, 0.5, 5000, 2), null,
            new SandboxHttpRequest("GET", "/", null, null, null)), ct);
    }

    /// <summary>One site request; <paramref name="greeting"/> is the instance's environment, so another value is another warm key.</summary>
    public async Task<HttpContext> SiteAsync(CancellationToken ct, string greeting = "hi", int timeoutMs = 5000)
    {
        await _cleanup.StartAsync(ct);
        var spec = JsonSerializer.SerializeToUtf8Bytes(
            new SandboxSiteRequest(Project, Image, SiteKey, new SandboxSiteLimits(128, 0.5, timeoutMs, 60_000, 1, 8, 1024),
                new Dictionary<string, string> { ["GREETING"] = greeting }, new SandboxSiteHttp("GET", "/", null, "shop.sites.test", [])),
            SandboxJsonContext.Default.SandboxSiteRequest);
        var context = new DefaultHttpContext { RequestAborted = ct };
        context.Request.Headers[SandboxSiteRequests.SpecHeader] = Convert.ToBase64String(spec).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        context.Response.Body = new MemoryStream();
        await Sites.HandleAsync(context);
        return context;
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
        _networks.Dispose();
        _gate.Dispose();
        _clients.Dispose();
        _dockerHttp.Dispose();
        _meters.Dispose();
    }

    /// <summary>A Docker that keeps the names of the containers it made and removed.</summary>
    public sealed class DockerNames : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new();

        /// <summary>The containers that exist now.</summary>
        public IReadOnlyCollection<string> Running => [.. _running.Keys];

        /// <summary>Runs before a container is created, while it does not exist yet.</summary>
        public Func<Task>? BeforeCreate { get; set; }

        /// <summary>What a create answers, when it is not Docker's own shape.</summary>
        public string? CreateAnswer { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath["/v1.44".Length..];
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            switch (request.Method.Method, parts[0])
            {
                case ("GET", "version"):
                    return Json("""{"Version":"29.0.0","ApiVersion":"1.51","MinAPIVersion":"1.24"}""");
                case ("GET", "info"):
                    return Json("""{"Runtimes":{"runc":{"path":"runc"}}}""");
                case ("GET", "images"):
                    return Json("{\"Id\":\"" + Image + "\",\"Config\":{\"Cmd\":[\"run\"],\"Labels\":{\"orvano.sandbox\":\"image\",\"orvano.instance\":\"unit\",\"orvano.project\":\""
                        + Project + "\"}}}");
                case ("GET", "networks"):
                case ("GET", "containers") when parts[1] == "json":
                    return Json("[]");
                case ("POST", "containers") when parts[1] == "create":
                    if (BeforeCreate is { } before)
                    {
                        await before();
                    }

                    _running[Uri.UnescapeDataString(request.RequestUri.Query["?name=".Length..])] = new CancellationTokenSource();
                    return Json(CreateAnswer ?? """{"Id":"c1","Warnings":[]}""", HttpStatusCode.Created);
                case ("GET", "containers") when parts[2] == "logs":
                    return _running.TryGetValue(parts[1], out var alive)
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SilentLog(alive.Token)) }
                        : Json("""{"message":"No such container"}""", HttpStatusCode.NotFound);
                case ("GET", "containers"):
                    return _running.ContainsKey(parts[1])
                        ? Json("""{"State":{"Status":"running","Running":true,"OOMKilled":false,"ExitCode":0,"Pid":1}}""")
                        : Json("""{"message":"No such container"}""", HttpStatusCode.NotFound);
                case ("DELETE", "containers"):
                    if (!_running.TryRemove(parts[1], out var removed))
                    {
                        return Json("""{"message":"No such container"}""", HttpStatusCode.NotFound);
                    }

                    await removed.CancelAsync();
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case ("POST", "containers") when !_running.ContainsKey(parts[1]):
                    return Json("""{"message":"No such container"}""", HttpStatusCode.NotFound);
                default:
                    return Json("{}");
            }
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    /// <summary>The log of a container that writes nothing: it ends when the container is removed.</summary>
    private sealed class SilentLog(CancellationToken removed) : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(removed, cancellationToken);
            try
            {
                await Task.Delay(Timeout.Infinite, either.Token);
            }
            catch (OperationCanceledException) when (removed.IsCancellationRequested)
            {
                // The container is gone.
            }

            return 0;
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
