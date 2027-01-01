using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Orvano.Executor.Guard;

/// <summary>
/// The bodies the guard lets through (spec 0101, AC-12): the one hardened container and network shape, written here a
/// second time by hand. It shares no code with <c>SandboxPolicy</c> or <c>DockerModels</c> on purpose, so a mistake there
/// is caught here. Every answer is a new body built from what was checked.
/// </summary>
internal static partial class GuardBodies
{
    private const string User = "10001:10001";
    private const string SandboxLabel = "orvano.sandbox";
    private const string InstanceLabel = "orvano.instance";
    private const string ProjectLabel = "orvano.project";

    private static readonly string[] Attach = ["AttachStdin", "AttachStdout", "AttachStderr", "Tty", "OpenStdin", "NetworkDisabled"];

    private static readonly IPNetwork[] PrivateRanges =
        [IPNetwork.Parse("10.0.0.0/8"), IPNetwork.Parse("172.16.0.0/12"), IPNetwork.Parse("192.168.0.0/16")];

    /// <summary>The create body of the container called <paramref name="name"/>.</summary>
    public static JsonObject Container(JsonDocument body, GuardName name, string extraRuntime)
    {
        var build = name.Kind == GuardNameKind.Build;
        var root = StrictObject.Parse(body);
        root.Text("Image", v => v.Length > 0);
        root.OptionalText("Hostname");
        root.OptionalText("WorkingDir");
        root.Texts("Env", _ => true);
        root.Texts("Cmd", _ => true);
        root.Text("User", v => v == User);
        root.Texts("Entrypoint", v => v is [""]);
        foreach (var flag in Attach)
        {
            root.Flag(flag, false);
        }

        var project = Labels(root, build ? "build" : "run", name.Instance);
        var network = $"orvano-sb-{name.Instance}-n-{project}";
        root.Object("HostConfig", h => HostConfig(h, build, network, extraRuntime));
        root.Object("NetworkingConfig", n => n.Object("EndpointsConfig", e => e.Object(network, Endpoint)));
        root.Done();
        return root.Output;
    }

    /// <summary>The create body of a project network.</summary>
    public static JsonObject Network(JsonDocument body)
    {
        var root = StrictObject.Parse(body);
        var name = GuardName.Network(root.Text("Name", v => GuardName.Network(v) is not null))!;
        root.Text("Driver", v => v == "bridge");
        root.Flag("Internal", true);
        root.Flag("Attachable", false);
        root.Flag("EnableIPv6", false);
        root.Flag("CheckDuplicate", true);
        root.Object("IPAM", ipam =>
        {
            ipam.Text("Driver", v => v == "default");
            ipam.Objects("Config", 1, 1, pool => pool.Text("Subnet", IsProjectSubnet));
        });
        root.Object("Options", options =>
        {
            options.Text("com.docker.network.bridge.inhibit_ipv4", v => v == "true");
            options.Text("com.docker.network.bridge.enable_icc", v => v == "true");
        });
        if (Labels(root, "network", name.Instance) != name.Project)
        {
            throw root.Refuse("Labels");
        }

        root.Done();
        return root.Output;
    }

    /// <summary>
    /// The body that joins the executor to a project network, at the one place it takes there. Answers the container it
    /// names, which the caller of this still has to hold to be the executor.
    /// </summary>
    public static (JsonObject Body, string Container) Connect(JsonDocument body)
    {
        var root = StrictObject.Parse(body);
        var container = root.Text("Container", IsContainerReference);
        root.Object("EndpointConfig", e => e.Object("IPAMConfig", c => c.Text("IPv4Address", IsExecutorAddress)));
        root.Done();
        return (root.Output, container);
    }

    /// <summary>The body that takes a container off a project network. Answers the container it names.</summary>
    public static (JsonObject Body, string Container) Disconnect(JsonDocument body)
    {
        var root = StrictObject.Parse(body);
        var container = root.Text("Container", IsContainerReference);
        root.Flag("Force", true);
        root.Done();
        return (root.Output, container);
    }

    /// <summary>The config of the image <paramref name="build"/> is committed to, for the project its repository names.</summary>
    public static JsonObject Commit(JsonDocument body, GuardName build)
    {
        var root = StrictObject.Parse(body);
        root.Text("User", v => v == User);
        root.Text("WorkingDir", _ => true);
        root.Texts("Env", _ => true);
        root.Texts("Cmd", _ => true);
        root.Texts("Entrypoint", v => v is [""]);
        if (Labels(root, "image", build.Instance) != build.Project)
        {
            throw root.Refuse("Labels");
        }

        root.Done();
        return root.Output;
    }

    private static void HostConfig(StrictObject h, bool build, string network, string extraRuntime)
    {
        h.Flag("Privileged", false);
        h.Flag("AutoRemove", false);
        h.Flag("PublishAllPorts", false);
        h.Flag("Init", true);
        h.Flag("ReadonlyRootfs", v => v || build);
        h.Texts("CapDrop", v => v is ["ALL"]);
        h.Texts("SecurityOpt", v => v.Count == 2 && v.Contains("no-new-privileges:true") && v.Contains("seccomp=builtin"));
        h.Object("Tmpfs", t => t.Text("/tmp", v => TmpfsText().IsMatch(v)));
        h.Text("NetworkMode", v => v == network);
        if (h.Has("Runtime"))
        {
            h.Text("Runtime", v => v is "runc" or "runsc" || v == extraRuntime);
        }

        var memory = h.Number("Memory", v => v > 0);
        h.Number("MemorySwap", v => v == memory);
        h.Number("NanoCpus", v => v > 0);
        h.Number("PidsLimit", v => v > 0);
        h.Number("ShmSize", v => v >= 0);
        h.Number("OomScoreAdj", v => v >= 0);

        var limits = new HashSet<string>(StringComparer.Ordinal);
        h.Objects("Ulimits", 1, 2, limit =>
        {
            limit.Text("Name", v => v is "nofile" or "fsize" && limits.Add(v));
            var soft = limit.Number("Soft", v => v > 0);
            limit.Number("Hard", v => v >= soft);
        });
        h.Object("RestartPolicy", r => r.Text("Name", v => v == "no"));
        h.Object("LogConfig", log =>
        {
            log.Text("Type", v => v == "json-file");
            log.Object("Config", c =>
            {
                c.Text("max-size", v => SizeText().IsMatch(v));
                c.Text("max-file", v => int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var files) && files is >= 1 and <= 10);
            });
        });
        if (h.Has("StorageOpt"))
        {
            h.Object("StorageOpt", s => s.Text("size", v => SizeText().IsMatch(v)));
        }
    }

    private static void Endpoint(StrictObject endpoint)
    {
        if (endpoint.Has("IPAMConfig"))
        {
            endpoint.Object("IPAMConfig", c => c.Text("IPv4Address", v => IsIpv4(v)));
        }
    }

    /// <summary>Exactly the three labels; answers the project they name.</summary>
    private static string Labels(StrictObject root, string kind, string instance)
    {
        var project = "";
        root.Object("Labels", labels =>
        {
            labels.Text(SandboxLabel, v => v == kind);
            labels.Text(InstanceLabel, v => v == instance);
            project = labels.Text(ProjectLabel, GuardName.IsProject);
        });
        return project;
    }

    private static bool IsProjectSubnet(string text) =>
        IPNetwork.TryParse(text, out var subnet) && subnet.ToString() == text && subnet.BaseAddress.AddressFamily == AddressFamily.InterNetwork
        && subnet.PrefixLength >= 24 && PrivateRanges.Any(range => range.Contains(subnet.BaseAddress));

    private static bool IsIpv4(string text) =>
        IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetwork && address.ToString() == text;

    // The third address of a private block of /28 or larger: the executor is .2 on every project network.
    private static bool IsExecutorAddress(string text) =>
        IsIpv4(text) && IPAddress.Parse(text) is var address && (address.GetAddressBytes()[3] & 0x0f) == 2 && PrivateRanges.Any(range => range.Contains(address));

    private static bool IsContainerReference(string text) => ContainerText().IsMatch(text);

    [GeneratedRegex("^rw,nosuid,nodev,size=[1-9][0-9]{0,8}m\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TmpfsText();

    [GeneratedRegex("^[1-9][0-9]{0,15}[kmg]?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SizeText();

    [GeneratedRegex("^[a-zA-Z0-9][a-zA-Z0-9_.-]{0,127}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerText();
}
