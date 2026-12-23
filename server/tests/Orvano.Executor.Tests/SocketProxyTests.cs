using DotNet.Testcontainers.Networks;
using Orvano.Executor.Tests.Support;

namespace Orvano.Executor.Tests;

/// <summary>
/// The two walls between the executor and Docker. <c>docker-guard</c> (spec 0101, AC-12) answers only the executor and
/// checks each request whole. The socket proxy behind it (spec 0053, AC-1) answers only the guard, and only the paths the
/// executor needs, on sandbox names only. A control container stands where a caller stands by carrying its name.
/// </summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class SocketProxyTests(SandboxEnvironment sandbox)
{
    private const string Api = "/v1.44";
    private const string Sandbox = "orvano-sb-test-r-000000000000";

    [Fact]
    public async Task A_caller_without_the_guards_name_is_refused_everything_by_the_proxy()
    {
        var statuses = await AskProxyAsync(alias: null, ("GET", $"{Api}/_ping", null), ("GET", $"{Api}/version", null));

        Assert.All(statuses, s => Assert.Equal(403, s.Status));
    }

    [Fact]
    public async Task A_caller_without_the_executors_name_is_refused_everything_by_the_guard()
    {
        var statuses = await AskGuardAsync(alias: null, ("GET", $"{Api}/_ping", null), ("GET", $"{Api}/version", null));

        Assert.All(statuses, s => Assert.Equal(403, s.Status));
    }

    [Fact]
    public async Task The_executors_name_reaches_docker_through_both_walls()
    {
        var statuses = await AskGuardAsync("orvano-executor", ("GET", $"{Api}/version", null), ("GET", $"{Api}/info", null));

        Assert.All(statuses, s => Assert.Equal(200, s.Status));
    }

    [Fact]
    public async Task The_guards_name_reaches_what_the_executor_needs_on_the_proxy()
    {
        var statuses = await AskProxyAsync("docker-guard",
            ("GET", $"{Api}/_ping", null),
            ("GET", $"{Api}/version", null),
            ("GET", $"{Api}/info", null),
            ("GET", $"{Api}/containers/json?all=1", null),
            ("GET", $"{Api}/networks", null));

        Assert.All(statuses, s => Assert.Equal(200, s.Status));
    }

    public static TheoryData<string, string, string?> Refused => new()
    {
        { "GET", $"{Api}/containers/orvano-test-postgres/json", null },
        { "POST", $"{Api}/containers/{Sandbox}/exec", """{"Cmd":["id"]}""" },
        { "POST", $"{Api}/exec/abc/start", "{}" },
        { "GET", $"{Api}/containers/{Sandbox}/archive?path=/", null },
        { "POST", $"{Api}/containers/{Sandbox}/attach", null },
        { "POST", $"{Api}/containers/{Sandbox}/update", "{}" },
        { "POST", $"{Api}/containers/orvano-test-postgres/kill", null },
        { "DELETE", $"{Api}/containers/orvano-test-postgres", null },
        { "POST", $"{Api}/containers/create", """{"Image":"node:22-alpine","HostConfig":{"Binds":["/:/host"]}}""" },
        { "POST", $"{Api}/containers/create", """{"Image":"node:22-alpine","HostConfig":{"Mounts":[{"Type":"bind","Source":"/","Target":"/host"}]}}""" },
        { "GET", $"{Api}/volumes", null },
        { "POST", $"{Api}/volumes/create", "{}" },
        { "POST", $"{Api}/build", null },
        { "GET", $"{Api}/images/node:22-alpine/get", null },
        { "POST", $"{Api}/images/load", null },
        { "DELETE", $"{Api}/images/node:22-alpine", null },
        { "POST", $"{Api}/images/node:22-alpine/push", null },
        { "GET", $"{Api}/secrets", null },
        { "GET", $"{Api}/swarm", null },
        { "GET", $"{Api}/plugins", null },
        { "GET", $"{Api}/system/df", null },
        { "GET", $"{Api}/events", null },
        { "POST", $"{Api}/networks/{OtherNetwork}/connect", """{"Container":"orvano-test-postgres"}""" },
        { "DELETE", $"{Api}/networks/bridge", null },
        { "POST", $"{Api}/session", null },
        { "GET", "/containers/json", null },
        { "GET", $"{Api}/containers/{Sandbox}/../orvano-test-postgres/json", null },
        { "GET", $"{Api}/containers/{Sandbox}/..%2forvano-test-postgres/json", null },
        { "GET", $"{Api}/containers/orvano-sb-test-r-%2e%2e%2f%2e%2e%2fsecrets/json", null },
        { "POST", $"{Api}/containers/{Sandbox}%2fexec", """{"Cmd":["id"]}""" },
        { "GET", $"{Api}/containers//orvano-test-postgres/json", null },
        { "GET", $"{Api}//containers/orvano-test-postgres/json", null },
    };

    private const string OtherNetwork = "orvano-test-data";

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task Everything_else_is_refused_by_the_proxy_and_by_the_guard(string method, string path, string? body)
    {
        var statuses = await Task.WhenAll(
            AskProxyAsync("docker-guard", (method, path, body)),
            AskGuardAsync("orvano-executor", (method, path, body)));

        Assert.All(statuses, s => Assert.Equal(403, s.Single().Status));
    }

    /// <summary>
    /// Spec 0101, AC-12: what the socket proxy cannot see (a privileged container, a volume mount, a commit of another
    /// container) never gets past the guard, even for the executor's own name, and nothing is made.
    /// </summary>
    [Fact]
    public async Task What_only_a_whole_request_shows_is_refused_by_the_guard_and_makes_nothing()
    {
        const string Privileged = "orvano-sb-test-r-ffffffffff01";
        const string Volume = "orvano-sb-test-r-ffffffffff02";
        const string Committed = "orvano-sb-img/test/guard-check";
        try
        {
            var statuses = await AskGuardAsync("orvano-executor",
                ("POST", $"{Api}/containers/create?name={Privileged}", """{"Image":"node:22-alpine","HostConfig":{"Privileged":true}}"""),
                ("POST", $"{Api}/containers/create?name={Volume}",
                    """{"Image":"node:22-alpine","HostConfig":{"Mounts":[{"Type":"volume","Source":"orvano-test-guard-volume","Target":"/data"}]}}"""),
                ("POST", $"{Api}/commit?container={sandbox.Proxy.Name.TrimStart('/')}&repo={Uri.EscapeDataString(Committed)}&tag=check", "{}"));

            Assert.All(statuses, s => Assert.Equal(403, s.Status));
            Assert.Empty(await DockerCli.ListAsync("container", "name=orvano-sb-test-r-ffffffffff0"));
            Assert.NotEqual(0, (await DockerCli.RunAsync("volume", "inspect", "orvano-test-guard-volume")).ExitCode);
            Assert.NotEqual(0, (await DockerCli.RunAsync("image", "inspect", $"{Committed}:check")).ExitCode);
        }
        finally
        {
            await DockerCli.RunAsync("rm", "-f", Privileged, Volume);
            await DockerCli.RunAsync("volume", "rm", "-f", "orvano-test-guard-volume");
            await DockerCli.RunAsync("image", "rm", "-f", $"{Committed}:check");
        }
    }

    [Fact]
    public async Task The_executor_has_no_way_to_the_proxy_and_the_guard_mounts_nothing()
    {
        var networks = (await DockerCli.InspectAsync(sandbox.Proxy.Id)).GetProperty("NetworkSettings").GetProperty("Networks").EnumerateObject().ToList();
        Assert.Equal(sandbox.SocketNetwork.Name, Assert.Single(networks).Name);

        var executor = (await DockerCli.InspectAsync(sandbox.Executor.Id)).GetProperty("NetworkSettings").GetProperty("Networks").EnumerateObject();
        Assert.DoesNotContain(executor, n => n.Name == sandbox.SocketNetwork.Name);

        var guard = (await DockerCli.InspectAsync(sandbox.Guard.Id)).GetProperty("Mounts").EnumerateArray();
        Assert.DoesNotContain(guard, m => m.GetProperty("Source").GetString()!.EndsWith("docker.sock", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_proxy_mounts_the_socket_read_only_and_runs_with_no_capabilities()
    {
        var inspect = await DockerCli.InspectAsync(sandbox.Proxy.Id);
        var mount = inspect.GetProperty("Mounts").EnumerateArray().Single();

        Assert.Equal("/var/run/docker.sock", mount.GetProperty("Destination").GetString());
        Assert.False(mount.GetProperty("RW").GetBoolean());
        Assert.True(inspect.GetProperty("HostConfig").GetProperty("ReadonlyRootfs").GetBoolean());
        Assert.Equal(["ALL"], inspect.GetProperty("HostConfig").GetProperty("CapDrop").EnumerateArray().Select(e => e.GetString()));
    }

    private Task<List<(string Request, int Status)>> AskProxyAsync(string? alias, params (string Method, string Path, string? Body)[] requests) =>
        AskAsync(sandbox.SocketNetwork, "docker-socket-proxy", alias, requests);

    private Task<List<(string Request, int Status)>> AskGuardAsync(string? alias, params (string Method, string Path, string? Body)[] requests) =>
        AskAsync(sandbox.DockerNetwork, "docker-guard", alias, requests);

    private static async Task<List<(string Request, int Status)>> AskAsync(
        INetwork network, string host, string? alias, (string Method, string Path, string? Body)[] requests)
    {
        const string Script = """
            const http = require('node:http');
            const list = JSON.parse(process.env.REQUESTS);
            (async () => {
              for (const [method, path, body] of list) {
                const status = await new Promise((resolve) => {
                  const req = http.request({ host: process.env.ASK, port: 2375, method, path, timeout: 5000,
                    headers: body ? { 'content-type': 'application/json' } : {} }, (res) => { res.resume(); resolve(res.statusCode); });
                  req.on('timeout', () => { req.destroy(); resolve(-1); });
                  req.on('error', () => resolve(-2));
                  if (body) req.write(body);
                  req.end();
                });
                console.log(`STATUS ${status} ${method} ${path}`);
              }
            })();
            """;
        var json = System.Text.Json.JsonSerializer.Serialize(requests.Select(r => new[] { r.Method, r.Path, r.Body }));
        var (_, output) = await SandboxEnvironment.RunControlAsync(network, alias,
            new Dictionary<string, string> { ["REQUESTS"] = json, ["ASK"] = host }, "node", "-e", Script);
        var lines = output.Split('\n').Where(l => l.StartsWith("STATUS ", StringComparison.Ordinal)).ToList();
        Assert.True(lines.Count == requests.Length, output);
        return [.. lines.Select(l => l.Split(' ', 3)).Select(p => (p[2], int.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture)))];
    }
}
