using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// <c>DomainDns</c> is the only code that asks DNS about a tenant's domain (spec 0083, AC-7): only
/// <c>Domains/DomainDns.cs</c> names the <c>DnsClient</c> package or resolves a name, and no file of the Sites module makes
/// an <c>HttpClient</c>, a socket or a TCP client, so nothing ever connects to a tenant's domain. The one other file that
/// may open a socket is the setup check's <c>Setup/InstanceProbe.cs</c> (spec 0091, AC-10), which connects only to
/// addresses <c>DomainDns</c> gave for the operator's own names.
/// </summary>
public sealed partial class DomainDnsAllowListTests
{
    private const string Module = "server/src/Modules/Orvano.Modules.Sites/";
    private const string Allowed = Module + "Domains/DomainDns.cs";
    private const string Probe = Module + "Setup/InstanceProbe.cs";

    [Fact]
    public void Only_domain_dns_queries_dns_and_nothing_in_sites_connects_out()
    {
        var root = RepoProjects.FindRepoRoot();
        var files = Directory.EnumerateFiles(Path.Combine(root, "server", "src"), "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.Split('/').Any(part => part is "bin" or "obj"))
            .ToList();

        var dnsOffenders = files.Where(path => path != Allowed && NamesDnsClient(File.ReadAllText(Path.Combine(root, path)))).ToList();
        Assert.True(dnsOffenders.Count == 0, $"Only {Allowed} may use DnsClient (spec 0083, AC-7). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, dnsOffenders)}");

        var outOffenders = files.Where(path => path.StartsWith(Module, StringComparison.Ordinal) && path != Allowed && path != Probe
            && ConnectsOut(File.ReadAllText(Path.Combine(root, path)))).ToList();
        Assert.True(outOffenders.Count == 0, $"Nothing in the Sites module but {Allowed} and {Probe} may resolve or connect (spec 0083, AC-7; spec 0091, AC-10). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, outOffenders)}");
        Assert.True(NamesDnsClient(File.ReadAllText(Path.Combine(root, Allowed))));

        // The probe opens sockets but never resolves a name: every address it connects to came from DomainDns.
        var probe = File.ReadAllText(Path.Combine(root, Probe));
        Assert.True(ConnectsOut(probe));
        Assert.DoesNotMatch(@"\bDns\.GetHost", probe);
    }

    [Theory]
    [InlineData("using DnsClient;")]
    [InlineData("var client = new DnsClient.LookupClient();")]
    public void The_dns_scan_catches_a_planted_use(string source) => Assert.True(NamesDnsClient(source));

    [Theory]
    [InlineData("using var http = new HttpClient();")]
    [InlineData("var addresses = await Dns.GetHostAddressesAsync(name);")]
    [InlineData("using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);")]
    [InlineData("using var tcp = new TcpClient();")]
    [InlineData("var client = factory.CreateClient(\"domains\");")]
    public void The_connect_scan_catches_a_planted_call(string source) => Assert.True(ConnectsOut(source));

    [Fact]
    public void The_connect_scan_leaves_plain_code_alone() => Assert.False(ConnectsOut("var route = routes.Find(context.Request.Headers.Host);"));

    internal static bool NamesDnsClient(string source) => DnsClientUse().IsMatch(source);

    internal static bool ConnectsOut(string source) => Connect().IsMatch(source);

    [GeneratedRegex(@"\bDnsClient\b", RegexOptions.CultureInvariant)]
    private static partial Regex DnsClientUse();

    [GeneratedRegex(@"\bnew\s+(?:HttpClient|Socket|TcpClient|UdpClient)\b|\bDns\.GetHost|\bCreateClient\(", RegexOptions.CultureInvariant)]
    private static partial Regex Connect();
}
