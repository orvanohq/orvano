using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// Checking a server's certificate opens no connection of its own where a tenant, a caller or a DNS record chose the
/// server (SR-34, spec 0097): every file of the server that makes a client able to speak TLS either sets
/// <c>OutboundTls.ChainPolicy()</c> or is named here with why it needs nothing. A new client fails this test until it
/// is on one of the two lists.
/// </summary>
public sealed partial class OutboundTlsAllowListTests
{
    private const string Source = "server/src/";

    /// <summary>Connects to an address someone other than the operator chose.</summary>
    private static readonly string[] Covered =
    [
        Source + "Modules/Orvano.Modules.Ai/OAuth/ClientMetadataFetcher.cs",
        Source + "Modules/Orvano.Modules.Email/Smtp/SmtpSender.cs",
        Source + "Modules/Orvano.Modules.Sites/Setup/InstanceProbe.cs",
        Source + "Modules/Orvano.Modules.Webhooks/Delivery/WebhookSender.cs",
    ];

    /// <summary>Connects only where the operator's own settings say, or never over TLS.</summary>
    private static readonly string[] Exempt =
    [
        // Fixed hosts of providers: the breached password range, and Google's and Apple's discovery documents.
        Source + "Modules/Orvano.Modules.Auth/AuthModule.cs",
        // The operator's buckets.
        Source + "Modules/Orvano.Modules.Backups/Targets/S3Target.cs",
        Source + "Modules/Orvano.Modules.Storage/Blobs/S3Client.cs",
        // GitHub, at the operator's GitHub:ApiUrl.
        Source + "Modules/Orvano.Modules.GitHub/Client/GitHubClient.cs",
        // The releases feed of the operator's Updates settings.
        Source + "Orvano.Infrastructure/Updates/UpdateServiceCollectionExtensions.cs",
        // The executor, on Orvano's own network.
        Source + "Modules/Orvano.Modules.Functions/Commands/ExecutorCommands.cs",
        Source + "Orvano.Infrastructure/Executor/ExecutorClient.cs",
        Source + "Orvano.Infrastructure/Executor/ExecutorClientRegistration.cs",
        // The executor's own: the Docker guard, the socket proxy and the containers it made, all plain HTTP.
        Source + "Orvano.Executor/Guard/GuardHost.cs",
        Source + "Orvano.Executor/Program.cs",
        Source + "Orvano.Executor/Sandbox/RunInvoker.cs",
        // The container's health check of its own process, and the operator's telemetry collector.
        Source + "Orvano.ServiceDefaults/HealthProbe.cs",
        Source + "Orvano.ServiceDefaults/Extensions.cs",
    ];

    [Fact]
    public void Every_client_sets_the_shared_policy_or_is_named_with_why_not()
    {
        var root = RepoProjects.FindRepoRoot();
        var clients = Files(root).Where(path => MakesClient(Code(root, path))).ToList();

        Assert.Equal(Covered.Concat(Exempt).Order(StringComparer.Ordinal), clients.Order(StringComparer.Ordinal));
        Assert.All(Covered, path => Assert.Matches(SetsPolicy(), Code(root, path)));
    }

    [Fact]
    public void Only_the_shared_policy_says_how_a_chain_is_built()
    {
        var root = RepoProjects.FindRepoRoot();

        Assert.Equal([Source + "Orvano.Infrastructure/Outbound/OutboundTls.cs"], Files(root).Where(path => MakesPolicy().IsMatch(Code(root, path))));
    }

    [Theory]
    [InlineData("var handler = new SocketsHttpHandler { };")]
    [InlineData("public static SocketsHttpHandler Handler() => new()")]
    [InlineData("using var client = new HttpClient();")]
    [InlineData("await using var tls = new SslStream(stream);")]
    [InlineData("using var smtp = new SmtpClient();")]
    [InlineData("private sealed class Mine : SmtpClient")]
    [InlineData("using var socket = new ClientWebSocket();")]
    [InlineData("services.AddHttpClient(\"hooks\");")]
    [InlineData("Client = new AmazonS3Client(config);")]
    [InlineData("tracing.AddOtlpExporter();")]
    public void The_scan_catches_a_planted_client(string source) => Assert.True(MakesClient(source));

    [Theory]
    [InlineData("public sealed class RunInvoker(IHttpClientFactory httpClients)")]
    [InlineData("metrics.AddHttpClientInstrumentation()")]
    public void The_scan_leaves_other_code_alone(string source) => Assert.False(MakesClient(source));

    internal static bool MakesClient(string source) => ClientPattern().IsMatch(source);

    [GeneratedRegex(@"\bnew\s+([\w.]+\.)?(HttpClient|HttpMessageInvoker|SocketsHttpHandler|HttpClientHandler|SslStream|SmtpClient|ImapClient|Pop3Client|ClientWebSocket|AmazonS3Client)\b|\b(SocketsHttpHandler|HttpClientHandler)\s+\w+\(\)\s*=>\s*new\b|:\s*SmtpClient\b|\b(AddHttpClient|AddOtlpExporter)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ClientPattern();

    [GeneratedRegex(@"\bCertificateChainPolicy\s*=[^;,]*\bOutboundTls\.ChainPolicy\(\)", RegexOptions.CultureInvariant)]
    private static partial Regex SetsPolicy();

    [GeneratedRegex(@"\bnew\s+X509(ChainPolicy|Chain)\b|\bX509(ChainPolicy|Chain)\s+\w+(\(\))?\s*=>?\s*new\b", RegexOptions.CultureInvariant)]
    private static partial Regex MakesPolicy();

    private static string Code(string root, string path) => CommentLine().Replace(File.ReadAllText(Path.Combine(root, path)), "");

    [GeneratedRegex(@"^\s*//.*$", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex CommentLine();

    private static IEnumerable<string> Files(string root) =>
        Directory.EnumerateFiles(Path.Combine(root, "server", "src"), "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => !path.Split('/').Any(part => part is "bin" or "obj"));
}
