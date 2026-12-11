using Orvano.Executor.Tests.Support;

namespace Orvano.Executor.Tests;

/// <summary>
/// The socket proxy's allowlist (spec 0053, AC-1): only the executor's name may call it, and only the paths the
/// executor needs, on sandbox names only. A control container stands where the executor stands by carrying its name.
/// </summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class SocketProxyTests(SandboxEnvironment sandbox)
{
    private const string Api = "/v1.44";
    private const string Sandbox = "orvano-sb-test-r-000000000000";

    [Fact]
    public async Task A_caller_without_the_executor_name_is_refused_everything()
    {
        var statuses = await AskAsync(alias: null, ("GET", $"{Api}/_ping", null), ("GET", $"{Api}/version", null));

        Assert.All(statuses, s => Assert.Equal(403, s.Status));
    }

    [Fact]
    public async Task The_executor_name_reaches_what_the_executor_needs()
    {
        var statuses = await AskAsync("orvano-executor",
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
    public async Task Everything_else_is_refused_even_for_the_executor_name(string method, string path, string? body)
    {
        var status = (await AskAsync("orvano-executor", (method, path, body))).Single();

        Assert.Equal(403, status.Status);
    }

    /// <summary>
    /// The residual risk of spec 0053, recorded: the proxy checks the method, the path and bind mounts, not the rest of
    /// a create body or the query, so these pass it. The executor's own policy check is the wall against them; #84
    /// replaces the proxy. A change to the proxy that closes one of these fails here, so the spec can be updated.
    /// </summary>
    [Fact]
    public async Task The_recorded_gaps_still_pass_the_proxy()
    {
        const string Privileged = "orvano-sb-test-r-ffffffffff01";
        const string Volume = "orvano-sb-test-r-ffffffffff02";
        const string Committed = "orvano-sb-img/test/recorded-gap";
        try
        {
            var statuses = await AskAsync("orvano-executor",
                ("POST", $"{Api}/containers/create?name={Privileged}", """{"Image":"node:22-alpine","HostConfig":{"Privileged":true}}"""),
                ("POST", $"{Api}/containers/create?name={Volume}",
                    """{"Image":"node:22-alpine","HostConfig":{"Mounts":[{"Type":"volume","Source":"orvano-test-gap-volume","Target":"/data"}]}}"""),
                ("POST", $"{Api}/commit?container={sandbox.Proxy.Name.TrimStart('/')}&repo={Uri.EscapeDataString(Committed)}&tag=gap", "{}"));

            Assert.All(statuses, s => Assert.Equal(201, s.Status));
        }
        finally
        {
            await DockerCli.RunAsync("rm", "-f", Privileged, Volume);
            await DockerCli.RunAsync("volume", "rm", "-f", "orvano-test-gap-volume");
            await DockerCli.RunAsync("image", "rm", "-f", $"{Committed}:gap");
        }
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

    private async Task<List<(string Request, int Status)>> AskAsync(string? alias, params (string Method, string Path, string? Body)[] requests)
    {
        const string Script = """
            const http = require('node:http');
            const list = JSON.parse(process.env.REQUESTS);
            (async () => {
              for (const [method, path, body] of list) {
                const status = await new Promise((resolve) => {
                  const req = http.request({ host: 'docker-socket-proxy', port: 2375, method, path, timeout: 5000,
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
        var (_, output) = await SandboxEnvironment.RunControlAsync(sandbox.DockerNetwork, alias,
            new Dictionary<string, string> { ["REQUESTS"] = json }, "node", "-e", Script);
        var lines = output.Split('\n').Where(l => l.StartsWith("STATUS ", StringComparison.Ordinal)).ToList();
        Assert.True(lines.Count == requests.Length, output);
        return [.. lines.Select(l => l.Split(' ', 3)).Select(p => (p[2], int.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture)))];
    }
}
