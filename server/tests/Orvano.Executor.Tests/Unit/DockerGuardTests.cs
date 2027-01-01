using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Orvano.Executor.Docker;
using Orvano.Executor.Guard;
using Orvano.Executor.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>
/// <c>docker-guard</c> (spec 0101, AC-12): every request the executor makes passes, with the body built again from what
/// was checked, and every other method, path, query and field is refused before it reaches the socket proxy.
/// </summary>
public sealed class DockerGuardTests
{
    private const string Api = "/v1.44";
    private const string Project = "prj_01m9k3hhx7e17rphgf4gyakzxx";
    private const string OtherProject = "prj_01m9k3hhx7e17rphgf4gyakzyy";
    private const string Run = "orvano-sb-unit-r-0123456789ab";
    private const string Build = "orvano-sb-unit-b-bld_1";
    private const string Network = $"orvano-sb-unit-n-{Project}";
    private const string Repo = $"orvano-sb-img/unit/{Project}";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Every_container_the_policy_builds_passes_unchanged(bool build, bool quota)
    {
        var body = JsonSerializer.SerializeToNode(ContainerBody(build, quota), DockerJsonContext.Default.ContainerCreateBody)!;

        var (status, sent) = await AskAsync("POST", $"{Api}/containers/create?name={(build ? Build : Run)}", body.ToJsonString());

        Assert.Equal(200, status);
        Assert.True(JsonNode.DeepEquals(body, JsonNode.Parse(sent!.Body)), sent.Body);
    }

    [Fact]
    public async Task The_network_the_policy_builds_passes_unchanged()
    {
        var body = NetworkBody();

        var (status, sent) = await AskAsync("POST", $"{Api}/networks/create", body.ToJsonString());

        Assert.Equal(200, status);
        Assert.True(JsonNode.DeepEquals(body, JsonNode.Parse(sent!.Body)), sent.Body);
    }

    [Fact]
    public async Task Every_call_of_the_docker_client_passes_the_guard()
    {
        var upstream = new Upstream();
        using var guard = Guard(upstream);
        using var http = new HttpClient(new ThroughGuard(guard.Proxy)) { BaseAddress = new Uri("http://docker-guard:2375") };
        var client = new DockerClient(http, Settings.Options());
        var ct = TestContext.Current.CancellationToken;

        await client.VersionAsync(ct);
        await client.InfoAsync(ct);
        await client.StartAsync(Run, ct);
        await client.KillAsync(Run, ct);
        await client.WaitAsync(Run, ct);
        await client.InspectContainerAsync(Build, size: true, ct);
        await client.InspectContainerAsync(Run, size: false, ct);
        await (await client.FollowLogsAsync(Run, ct, timestamps: true, since: "1766448000.123456789")).DisposeAsync();
        await (await client.FollowLogsAsync(Build, ct)).DisposeAsync();
        await client.PutArchiveAsync(Build, "/", new MemoryStream(new byte[10]), ct);
        await client.ListContainersAsync("orvano.instance=unit", ct);
        await client.ListNetworksAsync(ct);
        await client.InspectNetworkAsync(Network, ct);
        await client.ConnectAsync(Network, "orvano-executor-1", "10.213.4.2", ct);
        await client.DisconnectAsync(Network, Run, ct);
        await client.RemoveNetworkAsync(Network, ct);
        await client.InspectImageAsync("ghcr.io/orvanohq/orvano-runtime-node22:0.3.0-dev", ct);
        await client.InspectImageAsync("localhost/a@sha256:" + new string('a', 64), ct);
        await client.InspectImageAsync("sha256:" + new string('a', 64), ct);
        await client.InspectImageAsync($"{Repo}:bld_1", ct);
        await client.PullAsync("node:22-alpine", ct);
        await client.CommitAsync(Build, Repo, "bld_1", CommitOf(Project), ct);
        await client.ListImagesAsync("orvano.instance=unit", ct);
        await client.RemoveImageAsync($"{Repo}:bld_1", ct);
        await client.RemoveContainerAsync(Run, ct);

        // The unfiltered list is the guard's own question, whether the executor that joins is the caller.
        Assert.Single(upstream.Requests, r => r.Target == $"{Api}/containers/json");
        Assert.Equal(25, upstream.Requests.Count(r => r.Target != $"{Api}/containers/json"));
    }

    public static TheoryData<string, string> RefusedRequests => new()
    {
        { "GET", "/containers/json" },
        { "GET", "/v1.43/containers/json" },
        { "GET", "/v1.44" },
        { "GET", $"{Api}//containers/json" },
        { "GET", $"{Api}/containers/{Run}/../json" },
        { "GET", $"{Api}/containers/{Run}%2fjson" },
        { "GET", $"{Api}/containers/%6frvano-sb-unit-r-0123456789ab/json" },
        { "GET", $"http://docker-socket-proxy:2375{Api}/version" },
        { "GET", $"{Api}/containers/orvano-postgres-1/json" },
        { "GET", $"{Api}/containers/{Run}/archive?path=/" },
        { "GET", $"{Api}/containers/{Run}/json/" },
        { "GET", $"{Api}/containers/{Network}/json" },
        { "GET", $"{Api}/volumes" },
        { "GET", $"{Api}/events" },
        { "GET", $"{Api}/images/node:22-alpine/get" },
        { "HEAD", $"{Api}/_ping" },
        { "POST", $"{Api}/containers/{Run}/exec" },
        { "POST", $"{Api}/containers/{Run}/attach" },
        { "POST", $"{Api}/containers/{Run}/update" },
        { "POST", $"{Api}/containers/{Run}/rename?name=x" },
        { "POST", $"{Api}/build" },
        { "POST", $"{Api}/volumes/create" },
        { "POST", $"{Api}/images/load" },
        { "POST", $"{Api}/images/node:22-alpine/push" },
        { "PUT", $"{Api}/containers/{Run}/archive?path=/" },
        { "PUT", $"{Api}/containers/{Build}/archive" },
        { "PUT", $"{Api}/containers/{Build}/archive?path=/etc" },
        { "PUT", $"{Api}/containers/{Build}/archive?path=/&copyUIDGID=1" },
        { "DELETE", $"{Api}/images/node:22-alpine" },
        { "DELETE", $"{Api}/networks/bridge" },
        { "DELETE", $"{Api}/containers/{Run}?link=true" },
        { "DELETE", $"{Api}/containers/{Run}?force=true&force=true" },
        { "DELETE", $"{Api}/containers/{Run}?force=false" },
        { "DELETE", $"{Api}/containers/{Run}?Force=true" },
        { "GET", $"{Api}/containers/json?all=true;filters=x" },
        { "GET", $"{Api}/containers/json?all=true+" },
        { "GET", $"{Api}/containers/json?filters=%7B%22name%22%3A%5B%22x%22%5D%7D" },
        // A filter name that is half of a surrogate pair, which is no text.
        { "GET", $"{Api}/containers/json?filters=%7B%22%5Cud800%22%3A%5B%22x%22%5D%7D" },
        { "GET", $"{Api}/containers/{Run}/logs?tail=1" },
        { "POST", $"{Api}/containers/{Run}/kill?signal=KILL" },
        { "POST", $"{Api}/containers/{Run}/start?detachKeys=a" },
        { "POST", $"{Api}/images/create" },
        { "POST", $"{Api}/images/create?fromSrc=-" },
        { "POST", $"{Api}/images/create?fromImage=node&fromSrc=-" },
        { "POST", $"{Api}/images/create?fromImage=node&changes=USER%20root" },
        { "POST", $"{Api}/images/create?fromImage=http%3A%2F%2Fevil" },
        // Only an allowed reference, letter for letter (spec 0102, AC-11): another image, tag, registry or digest, and
        // the same reference in two parts, are refused.
        { "POST", $"{Api}/images/create?fromImage=busybox%3Alatest" },
        { "POST", $"{Api}/images/create?fromImage=node" },
        { "POST", $"{Api}/images/create?fromImage=node%3A22-alpine3" },
        { "POST", $"{Api}/images/create?fromImage=ghcr.io%2Flibrary%2Fnode%3A22-alpine" },
        { "POST", $"{Api}/images/create?fromImage=node%3A22-alpine%40sha256%3A{new string('a', 64)}" },
        { "POST", $"{Api}/images/create?fromImage=node&tag=22-alpine" },
    };

    [Theory]
    [MemberData(nameof(RefusedRequests))]
    public async Task Every_other_request_is_refused_and_never_sent(string method, string target)
    {
        var (status, sent) = await AskAsync(method, target, null);

        Assert.Equal(403, status);
        Assert.Null(sent);
    }

    [Theory]
    [InlineData($"container=orvano-postgres-1&repo={Repo}&tag=t")]
    [InlineData($"container={Run}&repo={Repo}&tag=t")]
    [InlineData($"container={Build}&repo=orvano&tag=t")]
    [InlineData($"container={Build}&repo=orvano-sb-img/other/{Project}&tag=t")]
    [InlineData($"container={Build}&repo=orvano-sb-img/unit/{OtherProject}&tag=t")]
    [InlineData($"container={Build}&repo={Repo}&tag=t&changes=USER%20root")]
    [InlineData($"container={Build}&repo={Repo}")]
    public async Task A_commit_outside_the_build_it_belongs_to_is_refused(string query)
    {
        var body = JsonSerializer.Serialize(CommitOf(Project), DockerJsonContext.Default.CommitBody);

        var (status, sent) = await AskAsync("POST", $"{Api}/commit?{query}", body);

        Assert.Equal(403, status);
        Assert.Null(sent);
    }

    private static readonly Dictionary<string, Action<JsonObject>> Strays = new()
    {
        ["User"] = b => b["User"] = "0:0",
        ["User missing"] = b => b.Remove("User"),
        ["Entrypoint"] = b => b["Entrypoint"] = new JsonArray("/bin/sh"),
        ["Tty"] = b => b["Tty"] = true,
        ["NetworkDisabled"] = b => b["NetworkDisabled"] = true,
        ["Volumes"] = b => b["Volumes"] = new JsonObject { ["/data"] = new JsonObject() },
        ["ExposedPorts"] = b => b["ExposedPorts"] = new JsonObject(),
        ["Healthcheck"] = b => b["Healthcheck"] = new JsonObject(),
        ["null"] = b => b["Volumes"] = null,
        ["user in lower case"] = b => b["user"] = "0:0",
        ["privileged in lower case"] = b => Host(b)["privileged"] = true,
        ["Labels kind"] = b => b["Labels"]!["orvano.sandbox"] = "build",
        ["Labels instance"] = b => b["Labels"]!["orvano.instance"] = "other",
        ["Labels project"] = b => b["Labels"]!["orvano.project"] = OtherProject,
        ["Labels extra"] = b => b["Labels"]!["com.docker.compose.project"] = "orvano",
        ["Env kind"] = b => b["Env"] = new JsonArray(1),
        ["Privileged"] = b => Host(b)["Privileged"] = true,
        ["AutoRemove"] = b => Host(b)["AutoRemove"] = true,
        ["PublishAllPorts"] = b => Host(b)["PublishAllPorts"] = true,
        ["Init"] = b => Host(b)["Init"] = false,
        ["ReadonlyRootfs"] = b => Host(b)["ReadonlyRootfs"] = false,
        ["CapDrop"] = b => Host(b)["CapDrop"] = new JsonArray(),
        ["CapAdd"] = b => Host(b)["CapAdd"] = new JsonArray("SYS_ADMIN"),
        ["CapAdd empty"] = b => Host(b)["CapAdd"] = new JsonArray(),
        ["SecurityOpt"] = b => Host(b)["SecurityOpt"] = new JsonArray("no-new-privileges:true", "seccomp=unconfined"),
        ["SecurityOpt more"] = b => Host(b)["SecurityOpt"]!.AsArray().Add("apparmor=unconfined"),
        ["Tmpfs options"] = b => Host(b)["Tmpfs"]!["/tmp"] = "rw,exec,size=64m",
        ["Tmpfs path"] = b => Host(b)["Tmpfs"]!["/run"] = "rw,nosuid,nodev,size=64m",
        ["NetworkMode"] = b => Host(b)["NetworkMode"] = "host",
        ["NetworkMode other project"] = b => Host(b)["NetworkMode"] = $"orvano-sb-unit-n-{OtherProject}",
        ["Runtime"] = b => Host(b)["Runtime"] = "nvidia",
        ["Memory"] = b => Host(b)["Memory"] = 0,
        ["MemorySwap"] = b => Host(b)["MemorySwap"] = -1,
        ["NanoCpus"] = b => Host(b)["NanoCpus"] = 0,
        ["PidsLimit"] = b => Host(b)["PidsLimit"] = -1,
        ["ShmSize"] = b => Host(b)["ShmSize"] = -1,
        ["OomScoreAdj"] = b => Host(b)["OomScoreAdj"] = -1000,
        ["Ulimits name"] = b => Host(b)["Ulimits"]![0]!["Name"] = "core",
        ["Ulimits hard"] = b => Host(b)["Ulimits"]![0]!["Hard"] = -1,
        ["Ulimits twice"] = b => Host(b)["Ulimits"]!.AsArray().Add(Host(b)["Ulimits"]![0]!.DeepClone()),
        ["RestartPolicy"] = b => Host(b)["RestartPolicy"]!["Name"] = "always",
        ["LogConfig type"] = b => Host(b)["LogConfig"]!["Type"] = "syslog",
        ["LogConfig option"] = b => Host(b)["LogConfig"]!["Config"]!["syslog-address"] = "tcp://evil",
        ["StorageOpt"] = b => Host(b)["StorageOpt"] = new JsonObject { ["dm.basesize"] = "1g" },
        ["second network"] = b => b["NetworkingConfig"]!["EndpointsConfig"]!["bridge"] = new JsonObject(),
        ["endpoint alias"] = b => b["NetworkingConfig"]!["EndpointsConfig"]![Network]!["Aliases"] = new JsonArray("postgres"),
        ["endpoint IPv6"] = b => b["NetworkingConfig"]!["EndpointsConfig"]![Network]!["IPAMConfig"]!["IPv4Address"] = "::1",
    };

    /// <summary>Host settings the guard refuses when they are there at all, even as null.</summary>
    private static readonly string[] Never =
    [
        "Binds", "Mounts", "Devices", "VolumesFrom", "Links", "ExtraHosts", "Dns", "Sysctls", "PortBindings", "PidMode", "IpcMode",
        "UTSMode", "UsernsMode", "CgroupnsMode", "GroupAdd", "OomKillDisable", "DeviceRequests", "DeviceCgroupRules", "CgroupParent",
        "MaskedPaths", "ReadonlyPaths", "VolumeDriver",
    ];

    public static TheoryData<string> StrayNames => [.. Strays.Keys, .. Never.Select(name => "never " + name)];

    [Theory]
    [MemberData(nameof(StrayNames))]
    public async Task A_container_that_strays_is_refused(string stray)
    {
        var body = JsonSerializer.SerializeToNode(ContainerBody(build: false, quota: false), DockerJsonContext.Default.ContainerCreateBody)!.AsObject();
        if (Strays.TryGetValue(stray, out var change))
        {
            change(body);
        }
        else
        {
            Host(body)[stray["never ".Length..]] = null;
        }

        var (status, sent) = await AskAsync("POST", $"{Api}/containers/create?name={Run}", body.ToJsonString());

        Assert.Equal(403, status);
        Assert.Null(sent);
    }

    [Theory]
    [InlineData("orvano-postgres-1")]
    [InlineData(Network)]
    [InlineData(Build)]
    public async Task A_run_body_under_another_kind_of_name_is_refused(string name)
    {
        var body = JsonSerializer.Serialize(ContainerBody(build: false, quota: false), DockerJsonContext.Default.ContainerCreateBody);

        Assert.Equal(403, (await AskAsync("POST", $"{Api}/containers/create?name={name}", body)).Status);
        Assert.Equal(403, (await AskAsync("POST", $"{Api}/containers/create", body)).Status);
    }

    [Theory]
    [InlineData("""{"User":"10001:10001",""", """{"User":"10001:10001","User":"0:0",""")]
    [InlineData("""{"Privileged":false""", """{"Privileged":true,"Privileged":false""")]
    [InlineData("""{"Privileged":false""", """{"Privileged":false,"PRIVILEGED":true""")]
    [InlineData("""{"Privileged":false""", """{/**/"Privileged":false""")]
    public async Task A_name_sent_twice_or_in_another_case_is_refused(string find, string replace)
    {
        var body = JsonSerializer.SerializeToNode(ContainerBody(build: false, quota: false), DockerJsonContext.Default.ContainerCreateBody)!.AsObject();
        var user = body["User"]!.DeepClone();
        body.Remove("User");
        body.Insert(0, "User", user);
        var text = body.ToJsonString();
        Assert.Contains(find, text, StringComparison.Ordinal);

        var (status, sent) = await AskAsync("POST", $"{Api}/containers/create?name={Run}", text.Replace(find, replace, StringComparison.Ordinal));

        Assert.Equal(403, status);
        Assert.Null(sent);
    }

    private static readonly Dictionary<string, Action<JsonObject>> NetworkStrays = new()
    {
        ["Name"] = b => b["Name"] = "bridge",
        ["Driver"] = b => b["Driver"] = "host",
        ["Internal"] = b => b["Internal"] = false,
        ["Attachable"] = b => b["Attachable"] = true,
        ["EnableIPv6"] = b => b["EnableIPv6"] = true,
        ["CheckDuplicate"] = b => b["CheckDuplicate"] = false,
        ["Ingress"] = b => b["Ingress"] = true,
        ["gateway"] = b => b["IPAM"]!["Config"]![0]!["Gateway"] = "10.213.4.1",
        ["public subnet"] = b => b["IPAM"]!["Config"]![0]!["Subnet"] = "8.8.8.0/24",
        ["wide subnet"] = b => b["IPAM"]!["Config"]![0]!["Subnet"] = "10.0.0.0/8",
        ["two subnets"] = b => b["IPAM"]!["Config"]!.AsArray().Add(new JsonObject { ["Subnet"] = "10.213.5.0/24" }),
        ["inhibit"] = b => b["Options"]!["com.docker.network.bridge.inhibit_ipv4"] = "false",
        ["option"] = b => b["Options"]!["com.docker.network.bridge.name"] = "docker0",
        ["project label"] = b => b["Labels"]!["orvano.project"] = OtherProject,
    };

    public static TheoryData<string> NetworkStrayNames => [.. NetworkStrays.Keys];

    [Theory]
    [MemberData(nameof(NetworkStrayNames))]
    public async Task A_network_that_strays_is_refused(string stray)
    {
        var body = NetworkBody();
        NetworkStrays[stray](body);

        Assert.Equal(403, (await AskAsync("POST", $"{Api}/networks/create", body.ToJsonString())).Status);
    }

    [Theory]
    [InlineData("0123456789ab", true)]
    [InlineData("orvano-executor-1", true)]
    [InlineData("0123456789a", false)]
    [InlineData("fedcba987654", false)]
    [InlineData("orvano-postgres-1", false)]
    [InlineData("nobody", false)]
    [InlineData(Run, false)]
    [InlineData(Build, false)]
    public async Task A_project_network_takes_only_the_executor_itself(string container, bool allowed)
    {
        var connect = await AskAsync("POST", $"{Api}/networks/{Network}/connect",
            $$$$"""{"Container":"{{{{container}}}}","EndpointConfig":{"IPAMConfig":{"IPv4Address":"10.213.4.2"}}}""");

        Assert.Equal(allowed ? 200 : 403, connect.Status);
    }

    [Theory]
    [InlineData("0123456789ab", true)]
    [InlineData("orvano-executor-1", true)]
    [InlineData(Run, true)]
    [InlineData("0123456789a", false)]
    [InlineData("fedcba987654", false)]
    [InlineData("orvano-postgres-1", false)]
    [InlineData("nobody", false)]
    public async Task Only_a_sandbox_container_and_the_executor_itself_leave_a_project_network(string container, bool allowed)
    {
        var disconnect = await AskAsync("POST", $"{Api}/networks/{Network}/disconnect", $$"""{"Container":"{{container}}","Force":true}""");

        Assert.Equal(allowed ? 200 : 403, disconnect.Status);
    }

    [Theory]
    [InlineData("""{"Container":"orvano-executor-1"}""")]
    [InlineData("""{"Container":"orvano-executor-1","EndpointConfig":{}}""")]
    [InlineData("""{"Container":"orvano-executor-1","EndpointConfig":{"IPAMConfig":{}}}""")]
    [InlineData("""{"Container":"orvano-executor-1","EndpointConfig":{"IPAMConfig":{"IPv4Address":"10.213.4.3"}}}""")]
    [InlineData("""{"Container":"orvano-executor-1","EndpointConfig":{"IPAMConfig":{"IPv4Address":"8.8.8.2"}}}""")]
    [InlineData("""{"Container":"orvano-executor-1","EndpointConfig":{"IPAMConfig":{"IPv4Address":"10.213.4.2"},"Aliases":["postgres"]}}""")]
    [InlineData("""{"Container":"orvano-executor-1","EndpointConfig":{"IPAMConfig":{"IPv4Address":"10.213.4.2","IPv6Address":"::1"}}}""")]
    [InlineData("""{"container":"orvano-executor-1","EndpointConfig":{"IPAMConfig":{"IPv4Address":"10.213.4.2"}}}""")]
    [InlineData("[]")]
    [InlineData("")]
    public async Task A_connect_body_that_strays_is_refused(string body) =>
        Assert.Equal(403, (await AskAsync("POST", $"{Api}/networks/{Network}/connect", body)).Status);

    [Fact]
    public async Task A_caller_that_is_not_the_executor_is_refused_everything()
    {
        var (status, sent) = await AskAsync("GET", $"{Api}/version", null, caller: "10.9.9.9");

        Assert.Equal(403, status);
        Assert.Null(sent);
    }

    [Fact]
    public async Task A_body_on_a_route_with_none_a_body_too_large_and_a_registry_login_are_refused()
    {
        Assert.Equal(403, (await AskAsync("POST", $"{Api}/containers/{Run}/start", "{}")).Status);
        Assert.Equal(403, (await AskAsync("POST", $"{Api}/images/create?fromImage=node%3A22-alpine", "x")).Status);
        Assert.Equal(403, (await AskAsync("POST", $"{Api}/images/create?fromImage=node%3A22-alpine", null, ("X-Registry-Auth", "e30="))).Status);
        Assert.Equal(403, (await AskAsync("POST", $"{Api}/networks/create", new string(' ', (2 << 20) + 1))).Status);
    }

    [Theory]
    [InlineData("""{"\ud800":1}""")]
    [InlineData("""{"Name":"\udc00"}""")]
    public async Task A_body_of_text_nobody_can_read_is_refused(string body)
    {
        var (status, sent) = await AskAsync("POST", $"{Api}/networks/create", body);

        Assert.Equal(403, status);
        Assert.Null(sent);
    }

    [Fact]
    public async Task No_header_of_the_caller_goes_on_and_an_archive_larger_than_a_body_does()
    {
        var (_, plain) = await AskAsync("GET", $"{Api}/version", null, ("X-Forwarded-For", "1.2.3.4"));
        var (status, archive) = await AskAsync("PUT", $"{Api}/containers/{Build}/archive?path=%2F", new string('a', 3 << 20));

        Assert.DoesNotContain("X-Forwarded-For", plain!.Headers, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(200, status);
        Assert.Equal(3 << 20, archive!.Body.Length);
    }

    [Fact]
    public async Task A_refusal_names_the_field_and_never_its_value()
    {
        var (_, _, answer) = await AnswerAsync("POST", $"{Api}/networks/{Network}/connect", """{"Container":"orvano-executor-1","EndpointConfig":{"IPAMConfig":{"IPv4Address":"10.213.4.2"}},"Secret":"hunter2"}""");
        var (_, _, odd) = await AnswerAsync("POST", $"{Api}/networks/{Network}/connect", """{"Container":"orvano-executor-1","EndpointConfig":{"IPAMConfig":{"IPv4Address":"10.213.4.2"}},"\nforged line":1}""");

        Assert.Equal("""{"message":"docker-guard refused the request: Secret"}""", answer);
        Assert.DoesNotContain("forged", odd, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_socket_proxy_that_does_not_answer_is_a_502()
    {
        using var guard = Guard(new Upstream { Down = true });

        Assert.Equal(502, (await SendAsync(guard.Proxy, "GET", $"{Api}/version", null, "127.0.0.1")).Status);
    }

    [Theory]
    [InlineData("unix:///var/run/docker.sock", "orvano-executor", "runc", "Guard:Upstream")]
    [InlineData("http://proxy:2375/v1.44", "orvano-executor", "runc", "Guard:Upstream")]
    [InlineData("http://proxy:2375", "", "runc", "Guard:ExecutorHost")]
    [InlineData("http://proxy:2375", "10.0.0.1", "runc", "Guard:ExecutorHost")]
    [InlineData("http://proxy:2375", "orvano-executor", "runc; rm", "Guard:Runtime")]
    public void A_bad_guard_setting_is_named(string upstream, string host, string runtime, string setting) =>
        Assert.Contains(setting, Assert.Single(new GuardSettings { Upstream = upstream, ExecutorHost = host, Runtime = runtime }.Problems()), StringComparison.Ordinal);

    [Fact]
    public void Pulls_are_the_executors_own_base_images()
    {
        // Both processes read the same two variables, so what the executor may build from is what the guard lets it pull.
        foreach (var (images, registry) in new[] { ("", "ghcr.io/orvanohq"), ("", "registry.example.com/team"), ("node:22-alpine, a/b@sha256:" + new string('a', 64), "ghcr.io/orvanohq") })
        {
            var guard = new GuardSettings { BaseImages = images, RuntimeRegistry = registry };
            var executor = new BuildSettings { BaseImages = images, RuntimeRegistry = registry };

            Assert.Empty(guard.Problems());
            Assert.NotEmpty(executor.BaseImageList);
            Assert.All(executor.BaseImageList, image => Assert.True(guard.AllowsPull(image), image));
            Assert.False(guard.AllowsPull("busybox:latest"));
        }
    }

    [Theory]
    [InlineData("node:22-alpine,not a ref", "ghcr.io/orvanohq", "Guard:BaseImages")]
    [InlineData("", "GHCR.io/orvanohq", "Guard:RuntimeRegistry")]
    public void A_bad_image_setting_is_named(string images, string registry, string setting) =>
        Assert.Contains(setting, Assert.Single(new GuardSettings { BaseImages = images, RuntimeRegistry = registry }.Problems()), StringComparison.Ordinal);

    private static JsonObject Host(JsonObject body) => body["HostConfig"]!.AsObject();

    private static SandboxPolicy Policy()
    {
        var options = Settings.Options();
        return new SandboxPolicy(options, new Naming(options));
    }

    private static ContainerCreateBody ContainerBody(bool build, bool quota) => Policy().Container(new ContainerPlan
    {
        Kind = build ? SandboxKind.Build : SandboxKind.Run,
        Name = build ? Build : Run,
        ProjectId = Project,
        Image = "sha256:" + new string('a', 64),
        Network = Network,
        Address = IPAddress.Parse("10.213.4.3"),
        ProxyAddress = IPAddress.Parse("10.213.4.2"),
        MemoryMb = 256,
        Cpus = 0.5,
        Cmd = ["node", "server.js"],
        DiskQuota = quota,
    });

    private static JsonObject NetworkBody() =>
        JsonSerializer.SerializeToNode(Policy().Network(Project, IPNetwork.Parse("10.213.4.0/24")), DockerJsonContext.Default.NetworkCreateBody)!.AsObject();

    private static CommitBody CommitOf(string project) => new()
    {
        User = "10001:10001",
        WorkingDir = "/workspace",
        Entrypoint = [""],
        Cmd = ["node", "server.js"],
        Env = ["HOME="],
        Labels = new Naming(Settings.Options()).Labels("image", project),
    };

    private static async Task<(int Status, Sent? Sent)> AskAsync(string method, string target, string? body,
        (string Name, string Value)? header = null, string caller = "127.0.0.1")
    {
        var (status, sent, _) = await AnswerAsync(method, target, body, header, caller);
        return (status, sent);
    }

    private static async Task<(int Status, Sent? Sent, string Answer)> AnswerAsync(string method, string target, string? body,
        (string Name, string Value)? header = null, string caller = "127.0.0.1")
    {
        var upstream = new Upstream();
        using var guard = Guard(upstream);
        var (status, answer) = await SendAsync(guard.Proxy, method, target, body, caller, header);

        // The guard's own look at the running containers is not the request.
        return (status, upstream.Requests.LastOrDefault(r => status == 200 || r.Target != $"{Api}/containers/json"), answer);
    }

    private static async Task<(int Status, string Answer)> SendAsync(GuardProxy proxy, string method, string target, string? body, string caller,
        (string Name, string Value)? header = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget = target;
        context.Connection.RemoteIpAddress = IPAddress.Parse(caller);
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body ?? ""));
        if (header is { } h)
        {
            context.Request.Headers[h.Name] = h.Value;
        }

        using var answer = new MemoryStream();
        context.Response.Body = answer;
        await proxy.HandleAsync(context);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(answer.ToArray()));
    }

    private static Guarded Guard(Upstream upstream)
    {
        // The executor's host is localhost here, so a loopback caller is the executor.
        var settings = new GuardSettings { ExecutorHost = "localhost", BaseImages = "node:22-alpine" };
        var http = new HttpClient(upstream) { BaseAddress = new Uri("http://docker-socket-proxy:2375") };
        return new Guarded(new GuardProxy(http, new ExecutorCaller(settings), settings, NullLogger<GuardProxy>.Instance), http);
    }

    private sealed record Guarded(GuardProxy Proxy, HttpClient Http) : IDisposable
    {
        public void Dispose() => Http.Dispose();
    }

    private sealed record Sent(string Method, string Target, string Headers, string Body);

    /// <summary>Docker behind the guard: records each request and answers enough for the client to read.</summary>
    private sealed class Upstream : HttpMessageHandler
    {
        public List<Sent> Requests { get; } = [];

        public bool Down { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Down)
            {
                throw new HttpRequestException(HttpRequestError.ConnectionError);
            }

            var target = request.RequestUri!.PathAndQuery;
            Requests.Add(new Sent(request.Method.Method, target, request.Headers.ToString(),
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            var answer = target == $"{Api}/containers/json"
                ? $$$"""
                  [{"Id":"0123456789ab{{{new string('0', 52)}}}","Names":["/orvano-executor-1"],"NetworkSettings":{"Networks":{"docker":{"IPAddress":"127.0.0.1"} } } },
                   {"Id":"fedcba987654{{{new string('0', 52)}}}","Names":["/orvano-postgres-1"],"NetworkSettings":{"Networks":{"data":{"IPAddress":"10.9.9.9"} } } }]
                  """
                : target == $"{Api}/networks" || target.Contains("/json?filters", StringComparison.Ordinal) || target.Contains("/json?all", StringComparison.Ordinal)
                    ? "[]"
                    : """{"Id":"x","StatusCode":0}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>Sends an <see cref="HttpClient"/>'s requests through the guard in memory.</summary>
    private sealed class ThroughGuard(GuardProxy proxy) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var (status, answer) = await DockerGuardTests.SendAsync(proxy, request.Method.Method, request.RequestUri!.PathAndQuery, body, "127.0.0.1");
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }
}
