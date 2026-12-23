using System.Text.Json;

namespace Orvano.Executor.Tests.Support;

/// <summary>Asserts every field spec 0053 AC-4 names on a live sandbox container's <c>docker inspect</c>.</summary>
internal static class Inspection
{
    public static void AssertHardened(JsonElement inspect, bool build, string runtime)
    {
        var config = inspect.GetProperty("Config");
        var host = inspect.GetProperty("HostConfig");

        Assert.Equal("10001:10001", config.GetProperty("User").GetString());
        Assert.Equal("sandbox", config.GetProperty("Hostname").GetString());
        Assert.False(config.GetProperty("Tty").GetBoolean());
        Assert.False(config.GetProperty("OpenStdin").GetBoolean());
        Assert.Equal(build ? "build" : "run", config.GetProperty("Labels").GetProperty("orvano.sandbox").GetString());
        Assert.Equal(SandboxEnvironment.Instance, config.GetProperty("Labels").GetProperty("orvano.instance").GetString());

        Assert.False(host.GetProperty("Privileged").GetBoolean());
        Assert.Equal(!build, host.GetProperty("ReadonlyRootfs").GetBoolean());
        Assert.Equal(["ALL"], host.GetProperty("CapDrop").EnumerateArray().Select(e => e.GetString()));
        Assert.True(host.GetProperty("CapAdd").ValueKind == JsonValueKind.Null || host.GetProperty("CapAdd").GetArrayLength() == 0);
        Assert.Equal(["no-new-privileges:true", "seccomp=builtin"], host.GetProperty("SecurityOpt").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(runtime, host.GetProperty("Runtime").GetString());
        Assert.True(host.GetProperty("Init").GetBoolean());
        Assert.True(host.GetProperty("Memory").GetInt64() > 0);
        Assert.Equal(host.GetProperty("Memory").GetInt64(), host.GetProperty("MemorySwap").GetInt64());
        Assert.True(host.GetProperty("NanoCpus").GetInt64() > 0);
        Assert.True(host.GetProperty("PidsLimit").GetInt64() > 0);
        Assert.Equal(build, host.GetProperty("Ulimits").EnumerateArray().Any(l => l.GetProperty("Name").GetString() == "fsize"));
        Assert.Equal(500, host.GetProperty("OomScoreAdj").GetInt32());
        Assert.Equal(16L * 1024 * 1024, host.GetProperty("ShmSize").GetInt64());
        Assert.Equal("no", host.GetProperty("RestartPolicy").GetProperty("Name").GetString());
        Assert.Equal("json-file", host.GetProperty("LogConfig").GetProperty("Type").GetString());
        Assert.Equal(build ? "16m" : "1m", host.GetProperty("LogConfig").GetProperty("Config").GetProperty("max-size").GetString());
        Assert.Equal("2", host.GetProperty("LogConfig").GetProperty("Config").GetProperty("max-file").GetString());
        Assert.StartsWith("rw,nosuid,nodev,size=", host.GetProperty("Tmpfs").GetProperty("/tmp").GetString(), StringComparison.Ordinal);
        Assert.Single(host.GetProperty("Tmpfs").EnumerateObject());
        Assert.Equal(JsonValueKind.Null, host.GetProperty("Binds").ValueKind);
        Assert.True(!host.TryGetProperty("Mounts", out var mounts) || mounts.ValueKind == JsonValueKind.Null || mounts.GetArrayLength() == 0);
        Assert.True(host.GetProperty("Devices").ValueKind == JsonValueKind.Null || host.GetProperty("Devices").GetArrayLength() == 0);
        Assert.True(host.GetProperty("PortBindings").ValueKind == JsonValueKind.Null || !host.GetProperty("PortBindings").EnumerateObject().Any());
        Assert.False(host.GetProperty("PublishAllPorts").GetBoolean());
        Assert.True(host.GetProperty("ExtraHosts").ValueKind == JsonValueKind.Null || host.GetProperty("ExtraHosts").GetArrayLength() == 0);
        Assert.StartsWith($"orvano-sb-{SandboxEnvironment.Instance}-n-prj_", host.GetProperty("NetworkMode").GetString(), StringComparison.Ordinal);
        Assert.True(host.GetProperty("PidMode").GetString() is "" or "private");
        Assert.True(host.GetProperty("IpcMode").GetString() is "" or "private");
        Assert.True(host.GetProperty("CgroupnsMode").GetString() is "" or "private");
        Assert.Equal("", host.GetProperty("UsernsMode").GetString());

        var networks = inspect.GetProperty("NetworkSettings").GetProperty("Networks").EnumerateObject().ToList();
        Assert.Single(networks);
        Assert.Empty(inspect.GetProperty("Mounts").EnumerateArray());
        Assert.True(inspect.GetProperty("Config").GetProperty("Volumes").ValueKind == JsonValueKind.Null);
    }
}
