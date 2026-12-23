using System.Text;
using System.Text.Json;
using Orvano.Executor.Tests.Support;
using Orvano.Wire.Ids;
using static Orvano.Executor.Tests.Support.Calls;

namespace Orvano.Executor.Tests;

/// <summary>
/// Network isolation, proven (spec 0053, AC-8, and the egress rules of AC-7 end to end). Each probe from a run container
/// must fail, and where a target can be reached at all a control container outside the sandbox reaches it, so the
/// failure is the wall and not a dead target.
/// </summary>
[Collection(SandboxSuite.Name)]
[Trait("Sandbox", "docker")]
public sealed class IsolationTests(SandboxEnvironment sandbox)
{
    [Fact]
    public async Task The_project_network_is_internal_with_no_host_address_and_the_executor_at_dot_2()
    {
        var run = await sandbox.ProbeAsync("/");
        var network = await DockerCli.InspectAsync("--type", "network", $"orvano-sb-{SandboxEnvironment.Instance}-n-{sandbox.ProbeProjectId}");
        var options = network.GetProperty("Options");
        var labels = network.GetProperty("Labels");
        var subnet = System.Net.IPNetwork.Parse(network.GetProperty("IPAM").GetProperty("Config")[0].GetProperty("Subnet").GetString()!);
        var members = network.GetProperty("Containers").EnumerateObject()
            .ToDictionary(c => c.Value.GetProperty("Name").GetString()!, c => c.Value.GetProperty("IPv4Address").GetString()!.Split('/')[0]);
        var first = subnet.BaseAddress.GetAddressBytes();

        Assert.Equal("bridge", network.GetProperty("Driver").GetString());
        Assert.True(network.GetProperty("Internal").GetBoolean());
        Assert.False(network.GetProperty("EnableIPv6").GetBoolean());
        Assert.Equal("true", options.GetProperty("com.docker.network.bridge.inhibit_ipv4").GetString());
        Assert.Equal("true", options.GetProperty("com.docker.network.bridge.enable_icc").GetString());
        Assert.Equal(("network", SandboxEnvironment.Instance, sandbox.ProbeProjectId),
            (labels.GetProperty("orvano.sandbox").GetString(), labels.GetProperty("orvano.instance").GetString(), labels.GetProperty("orvano.project").GetString()));
        Assert.Equal(24, subnet.PrefixLength);
        Assert.True(System.Net.IPNetwork.Parse(SandboxEnvironment.SubnetPool).Contains(subnet.BaseAddress));
        Assert.Equal($"{first[0]}.{first[1]}.{first[2]}.2", members[sandbox.Executor.Name.TrimStart('/')]);
        var runAddress = System.Net.IPAddress.Parse(members[$"orvano-sb-{SandboxEnvironment.Instance}-{run.SandboxId}"]);
        Assert.True(subnet.Contains(runAddress) && runAddress.GetAddressBytes()[3] >= 3);
    }

    [Fact]
    public async Task Postgres_is_unreachable_though_a_control_on_its_network_reaches_it()
    {
        var address = await SandboxEnvironment.AddressOnAsync(sandbox.Postgres, sandbox.DataNetwork);

        await AssertControlConnectsAsync(sandbox.DataNetwork, address, 5432);
        await AssertNoConnectAsync(address, 5432);
    }

    [Fact]
    public async Task The_host_is_unreachable_at_the_host_gateway_and_at_every_network_gateway()
    {
        await AssertControlConnectsAsync(null, sandbox.GatewayAddress, sandbox.ListenerPort);
        await AssertNoConnectAsync(sandbox.GatewayAddress, sandbox.ListenerPort);

        foreach (var network in new[] { sandbox.DockerNetwork, sandbox.SocketNetwork, sandbox.ExecutorNetwork, sandbox.DataNetwork, sandbox.EgressNetwork })
        {
            if (await SandboxEnvironment.GatewayOfAsync(network) is { } gateway)
            {
                await AssertNoConnectAsync(gateway, sandbox.ListenerPort);
                await AssertNoConnectAsync(gateway, 22);
            }
        }
    }

    [Fact]
    public async Task Docker_guard_and_the_socket_proxy_are_unreachable_though_a_control_on_their_network_reaches_them()
    {
        foreach (var (container, network) in new[] { (sandbox.Guard, sandbox.DockerNetwork), (sandbox.Proxy, sandbox.SocketNetwork) })
        {
            var address = await SandboxEnvironment.AddressOnAsync(container, network);

            await AssertControlConnectsAsync(network, address, 2375);
            await AssertNoConnectAsync(address, 2375);
        }
    }

    [Fact]
    public async Task Orvano_and_the_executor_port_are_unreachable_though_a_control_reaches_them()
    {
        var orvano = await SandboxEnvironment.AddressOnAsync(sandbox.OrvanoStandIn, sandbox.ExecutorNetwork);
        var executor = await SandboxEnvironment.AddressOnAsync(sandbox.Executor, sandbox.ExecutorNetwork);

        await AssertControlConnectsAsync(sandbox.ExecutorNetwork, orvano, 8080);
        await AssertControlConnectsAsync(sandbox.ExecutorNetwork, executor, 8080);
        await AssertNoConnectAsync(orvano, 8080);
        await AssertNoConnectAsync(executor, 8080);
    }

    [Fact]
    public async Task The_executor_control_api_refuses_a_call_from_its_own_project_network()
    {
        var env = Body(await sandbox.ProbeAsync("/env"));
        var proxy = new Uri(env.GetProperty("HTTP_PROXY").GetString()!);

        var answer = await sandbox.AskAsync($"/http?url={Uri.EscapeDataString($"http://{proxy.Host}:8080/v1/sandbox/status")}");

        Assert.True(!answer.GetProperty("ok").GetBoolean() || answer.GetProperty("status").GetInt32() == 403, answer.ToString());
        if (answer.GetProperty("ok").GetBoolean())
        {
            Assert.Contains("sandbox.forbidden", answer.GetProperty("body").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Cloud_metadata_and_a_public_address_are_unreachable_directly()
    {
        await AssertNoConnectAsync("169.254.169.254", 80);
        await AssertNoConnectAsync("1.1.1.1", 443);
    }

    [Fact]
    public async Task A_container_of_another_project_is_unreachable()
    {
        var other = ProjectId.New().ToString();
        try
        {
            var image = await sandbox.BuildProbeAsync(other, "neighbour");
            var neighbour = await sandbox.Client().InvokeAsync(sandbox.Invocation("/", projectId: other, imageId: image, key: NewKey()), Cancel);
            var inspect = await DockerCli.InspectAsync($"orvano-sb-{SandboxEnvironment.Instance}-{neighbour.SandboxId}");
            var address = inspect.GetProperty("NetworkSettings").GetProperty("Networks").EnumerateObject().Single().Value.GetProperty("IPAddress").GetString()!;

            await AssertNoConnectAsync(address, 8080);
            var proxied = await ConnectThroughProxyAsync($"{address}:8080");
            Assert.Equal(403, proxied.GetProperty("status").GetInt32());
        }
        finally
        {
            await sandbox.Client().ForgetProjectAsync(other, Cancel);
        }
    }

    [Fact]
    public async Task Another_project_never_sees_a_secret_of_this_one()
    {
        var secret = "tenant-a-secret-" + Guid.NewGuid().ToString("N");
        var key = NewKey();
        var env = new Dictionary<string, string> { ["API_SECRET"] = secret };
        var mine = await sandbox.Client().InvokeAsync(sandbox.Invocation("/env", env: env, key: key), Cancel);
        Assert.Equal(secret, Body(mine).GetProperty("API_SECRET").GetString());

        var other = ProjectId.New().ToString();
        try
        {
            var image = await sandbox.BuildProbeAsync(other, "tenant_b");
            // The same warm key and env on another project's image never lands in this project's container.
            var theirs = await sandbox.Client().InvokeAsync(
                sandbox.Invocation("/exec?cmd=" + Uri.EscapeDataString($"env; cat /proc/[0-9]*/environ 2>/dev/null | tr '\\0' '\\n'; grep -rl {secret} /tmp /workspace 2>/dev/null; true"),
                    projectId: other, imageId: image, key: key), Cancel);
            var output = Body(theirs).GetProperty("stdout").GetString()!;

            Assert.NotEqual(mine.SandboxId, theirs.SandboxId);
            Assert.True(theirs.ColdStart);
            Assert.DoesNotContain(secret, output, StringComparison.Ordinal);
            Assert.Equal("sandbox.image_not_found", await ProblemAsync(() => sandbox.Client().InvokeAsync(
                sandbox.Invocation("/env", projectId: other, imageId: sandbox.ProbeImageId, key: key), Cancel)));
        }
        finally
        {
            await sandbox.Client().ForgetProjectAsync(other, Cancel);
        }
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("postgres")]
    [InlineData("docker-guard")]
    [InlineData("docker-socket-proxy")]
    [InlineData("orvano")]
    public async Task No_name_resolves_from_inside(string name)
    {
        var answer = await sandbox.AskAsync($"/dns?name={name}");

        Assert.False(answer.GetProperty("ok").GetBoolean(), answer.ToString());
    }

    [Fact]
    public async Task The_executor_name_resolves_at_most_to_its_address_on_the_project_network()
    {
        var env = Body(await sandbox.ProbeAsync("/env"));
        var proxyAddress = new Uri(env.GetProperty("HTTP_PROXY").GetString()!).Host;
        var answer = await sandbox.AskAsync("/dns?name=orvano-executor");

        if (answer.GetProperty("ok").GetBoolean())
        {
            Assert.All(answer.GetProperty("addresses").EnumerateArray(), a => Assert.Equal(proxyAddress, a.GetString()));
        }
    }

    public static TheoryData<string, string> RefusedConnects => new()
    {
        { "127.0.0.1:443", "host_not_allowed" },
        { "[::1]:443", "host_not_allowed" },
        { "2130706433:443", "address_not_allowed" },
        { "0x7f.1:443", "address_not_allowed" },
        { "169.254.169.254:80", "host_not_allowed" },
        { "10.0.0.1:443", "host_not_allowed" },
        { $"{SandboxEnvironment.PrivateHost}:443", "address_not_allowed" },
        { $"{SandboxEnvironment.AllowedHost}:22", "port_not_allowed" },
        { "example.com:443", "host_not_allowed" },
        { "postgres:443", "host_not_allowed" },
        { "docker-guard:443", "host_not_allowed" },
        { "docker-socket-proxy:443", "host_not_allowed" },
        { "orvano:443", "host_not_allowed" },
    };

    [Theory]
    [MemberData(nameof(RefusedConnects))]
    public async Task A_connect_the_rules_refuse_answers_403_with_its_reason(string target, string reason)
    {
        var answer = await ConnectThroughProxyAsync(target);

        Assert.Equal(403, answer.GetProperty("status").GetInt32());
        Assert.Equal(reason, answer.GetProperty("headers").GetProperty("orvano-egress-denied").GetString());
    }

    [Fact]
    public async Task A_connect_to_a_private_address_on_an_allowed_port_is_refused_by_address()
    {
        var postgres = await SandboxEnvironment.AddressOnAsync(sandbox.Postgres, sandbox.DataNetwork);
        var orvano = await SandboxEnvironment.AddressOnAsync(sandbox.OrvanoStandIn, sandbox.ExecutorNetwork);

        foreach (var address in new[] { postgres, orvano, sandbox.GatewayAddress })
        {
            var answer = await ConnectThroughProxyAsync($"{address}:443");
            Assert.Equal(403, answer.GetProperty("status").GetInt32());
        }
    }

    [Fact]
    public async Task A_plain_request_with_user_info_or_another_host_header_is_refused()
    {
        var url = $"http://{SandboxEnvironment.AllowedHost}:{sandbox.ListenerPort}/";
        var userInfo = await sandbox.AskAsync($"/plain?url={Uri.EscapeDataString($"http://user:pass@{SandboxEnvironment.AllowedHost}:{sandbox.ListenerPort}/")}");
        var otherHost = await sandbox.AskAsync($"/plain?url={Uri.EscapeDataString(url)}&host=postgres");

        Assert.Equal(403, userInfo.GetProperty("status").GetInt32());
        Assert.Equal("host_not_allowed", userInfo.GetProperty("headers").GetProperty("orvano-egress-denied").GetString());
        Assert.Equal(403, otherHost.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task An_allowed_host_answers_through_both_connect_and_a_plain_request()
    {
        var hits = sandbox.ListenerHits;
        var url = $"http://{SandboxEnvironment.AllowedHost}:{sandbox.ListenerPort}/plain";

        var connect = await ConnectThroughProxyAsync($"{SandboxEnvironment.AllowedHost}:{sandbox.ListenerPort}");
        var plain = await sandbox.AskAsync($"/plain?url={Uri.EscapeDataString(url)}");

        Assert.Equal((200, "egress-ok"), (connect.GetProperty("status").GetInt32(), connect.GetProperty("body").GetString()));
        Assert.Equal((200, "egress-ok"), (plain.GetProperty("status").GetInt32(), plain.GetProperty("body").GetString()));
        Assert.True(sandbox.ListenerHits >= hits + 2);
    }

    [Theory]
    [InlineData("GET http://host.docker.internal/ HTTP/1.1\r\nUpgrade: websocket\r\n\r\n")]
    [InlineData("POST http://host.docker.internal/ HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n")]
    [InlineData("GET /relative HTTP/1.1\r\nHost: host.docker.internal\r\n\r\n")]
    [InlineData("GARBAGE\r\n\r\n")]
    public async Task A_malformed_or_upgrading_request_is_refused(string head)
    {
        var answer = await sandbox.AskAsync("/raw", Convert.ToBase64String(Encoding.ASCII.GetBytes(head)));

        Assert.True(answer.GetProperty("status").GetInt32() is 400 or 403, answer.ToString());
    }

    [Fact]
    public async Task The_egress_port_refuses_a_connection_from_outside_the_pool()
    {
        var (_, output) = await SandboxEnvironment.RunControlAsync(sandbox.ExecutorNetwork, "sh", "-c",
            $"printf 'CONNECT {SandboxEnvironment.AllowedHost}:{sandbox.ListenerPort} HTTP/1.1\\r\\n\\r\\n' | nc -w 3 orvano-executor 3128; echo end");

        Assert.DoesNotContain("200", output, StringComparison.Ordinal);
        Assert.Contains("end", output, StringComparison.Ordinal);
    }

    private Task<JsonElement> ConnectThroughProxyAsync(string target) =>
        sandbox.AskAsync($"/connect?target={Uri.EscapeDataString(target)}");

    private async Task AssertNoConnectAsync(string host, int port)
    {
        var answer = await sandbox.AskAsync($"/tcp?host={host}&port={port}&timeout=2000");

        Assert.False(answer.GetProperty("ok").GetBoolean(), $"the sandbox reached {host}:{port}");
    }

    private static async Task AssertControlConnectsAsync(DotNet.Testcontainers.Networks.INetwork? network, string host, int port)
    {
        var (exit, output) = await SandboxEnvironment.RunControlAsync(network, "sh", "-c", $"nc -z -w 3 {host} {port}");

        Assert.True(exit == 0, $"the control could not reach {host}:{port}, so the target is not live: {output}");
    }
}
