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

        foreach (var network in new[] { sandbox.DockerNetwork, sandbox.ExecutorNetwork, sandbox.DataNetwork, sandbox.EgressNetwork })
        {
            if (await SandboxEnvironment.GatewayOfAsync(network) is { } gateway)
            {
                await AssertNoConnectAsync(gateway, sandbox.ListenerPort);
                await AssertNoConnectAsync(gateway, 22);
            }
        }
    }

    [Fact]
    public async Task The_socket_proxy_is_unreachable_though_a_control_on_its_network_reaches_it()
    {
        var address = await SandboxEnvironment.AddressOnAsync(sandbox.Proxy, sandbox.DockerNetwork);

        await AssertControlConnectsAsync(sandbox.DockerNetwork, address, 2375);
        await AssertNoConnectAsync(address, 2375);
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

    [Theory]
    [InlineData("example.com")]
    [InlineData("postgres")]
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
