using System.Text.RegularExpressions;

namespace Orvano.ArchitectureTests;

/// <summary>
/// The one webhook sender (spec 0057, "Outbound guard"): in the Webhooks module only <c>Delivery/WebhookSender.cs</c> may
/// make an <c>HttpClient</c> or a message handler, or ask <c>IHttpClientFactory</c> for one, so every webhook request
/// goes through <c>GuardedConnector</c> with no proxy, redirect or resilience handler. Spec 0066 adds the GitHub module,
/// where only <c>Client/GitHubClient.cs</c> may, so every call to GitHub takes the same guard.
/// </summary>
public sealed partial class OutboundGuardAllowListTests
{
    private const string Webhooks = "server/src/Modules/Orvano.Modules.Webhooks/";

    private const string Sender = Webhooks + "Delivery/WebhookSender.cs";

    private const string GitHub = "server/src/Modules/Orvano.Modules.GitHub/";

    private const string GitHubSender = GitHub + "Client/GitHubClient.cs";

    private static readonly string[] SkippedFolders = ["bin", "obj"];

    [Fact]
    public void Only_the_client_makes_an_http_client_in_the_github_module()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(Path.Combine(root, GitHub))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => path != GitHubSender && MakesClient(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only {GitHubSender} may make an HttpClient or handler in the GitHub module (spec 0066). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Fact]
    public void The_github_client_connects_through_the_guard_with_redirects_and_the_proxy_off()
    {
        var source = File.ReadAllText(Path.Combine(RepoProjects.FindRepoRoot(), GitHubSender));
        Assert.Contains("ConnectCallback = connector.ConnectAsync", source, StringComparison.Ordinal);
        Assert.Contains("UseProxy = false", source, StringComparison.Ordinal);
        Assert.Contains("ActivityHeadersPropagator = null", source, StringComparison.Ordinal);
        Assert.Contains("AllowAutoRedirect = false", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_the_sender_makes_an_http_client_in_the_webhooks_module()
    {
        var root = RepoProjects.FindRepoRoot();
        var offenders = SourceFiles(Path.Combine(root, Webhooks))
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => path != Sender && MakesClient(File.ReadAllText(Path.Combine(root, path))))
            .ToList();

        Assert.True(offenders.Count == 0,
            $"Only {Sender} may make an HttpClient or handler in the Webhooks module (spec 0057). Found in:{Environment.NewLine}{string.Join(Environment.NewLine, offenders)}");
    }

    [Fact]
    public void The_sender_connects_through_the_guard_with_redirects_and_the_proxy_off()
    {
        var source = File.ReadAllText(Path.Combine(RepoProjects.FindRepoRoot(), Sender));
        Assert.Contains("ConnectCallback = connector.ConnectAsync", source, StringComparison.Ordinal);
        Assert.Contains("UseProxy = false", source, StringComparison.Ordinal);
        Assert.Contains("ActivityHeadersPropagator = null", source, StringComparison.Ordinal);
        Assert.Contains("AllowAutoRedirect = false", source, StringComparison.Ordinal);
        Assert.Contains("HttpVersionPolicy.RequestVersionExact", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("using var client = new HttpClient();")]
    [InlineData("var handler = new SocketsHttpHandler { };")]
    [InlineData("var h = new HttpClientHandler();")]
    [InlineData("public Job(IHttpClientFactory factory)")]
    [InlineData("services.AddHttpClient(\"hooks\");")]
    public void The_scan_catches_a_planted_client(string source) => Assert.True(MakesClient(source));

    [Theory]
    [InlineData("await sender.SendAsync(request, ct);")]
    [InlineData("// No HttpClientFactory here.")]
    public void The_scan_leaves_other_code_alone(string source) => Assert.False(MakesClient(source));

    internal static bool MakesClient(string source) => ClientPattern().IsMatch(source);

    [GeneratedRegex(@"\bnew\s+(HttpClient|SocketsHttpHandler|HttpClientHandler)\b|\bIHttpClientFactory\b|\bAddHttpClient\b", RegexOptions.CultureInvariant)]
    private static partial Regex ClientPattern();

    private static IEnumerable<string> SourceFiles(string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory, "*.cs"))
        {
            yield return file;
        }

        foreach (var sub in Directory.EnumerateDirectories(directory).Where(d => !SkippedFolders.Contains(Path.GetFileName(d))))
        {
            foreach (var file in SourceFiles(sub))
            {
                yield return file;
            }
        }
    }
}
