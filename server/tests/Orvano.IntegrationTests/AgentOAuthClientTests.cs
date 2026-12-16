using System.Net;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Orvano.Modules.Ai.OAuth;
using static Orvano.IntegrationTests.AgentOAuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0063, AC-24: the official C# MCP client signs in with OAuth, lists the tools and calls one.</summary>
public sealed class AgentOAuthClientTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Plays the browser: opens the authorize link, approves with a developer's session and the cookie, and hands back the answer.</summary>
    private static Func<AuthorizationCallbackContext, CancellationToken, Task<AuthorizationResult?>> Browser(OrvanoAppFactory host, TestSession developer, string project,
        List<string> seen) =>
        async (context, cancellationToken) =>
        {
            using var browser = host.Client();
            seen.Add(context.AuthorizationUri.ToString());
            using var opened = await browser.GetAsync(context.AuthorizationUri, cancellationToken);
            Assert.Equal(HttpStatusCode.Redirect, opened.StatusCode);
            var handle = HandleOf(opened)!;
            var redirect = await browser.ApproveAsync(developer, handle, project, cancellationToken, scopes: ["database.read"]);
            Assert.StartsWith(context.RedirectUri.ToString(), redirect, StringComparison.Ordinal);
            var answer = QueryOf(redirect);
            return (AuthorizationResult?)new AuthorizationResult { Code = answer["code"], State = answer.GetValueOrDefault("state"), Iss = answer.GetValueOrDefault("iss") };
        };

    private static async Task<McpClient> ConnectAsync(OrvanoAppFactory host, string origin, ClientOAuthOptions oauth)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(origin + "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            Name = "orvano-oauth-tests",
            OAuth = oauth,
        }, host.Client(), loggerFactory: null, ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, new McpClientOptions
        {
            ClientInfo = new Implementation { Name = "orvano-oauth-tests", Version = "1.0.0" },
            DiscoverProbeTimeout = Timeout.InfiniteTimeSpan,
        }, loggerFactory: null, Cancel);
    }

    private static async Task ListAndCallAsync(McpClient mcp)
    {
        var tools = await mcp.ListToolsAsync(cancellationToken: Cancel);
        Assert.Contains(tools, t => t.Name == "describe_schema");
        var result = await mcp.CallToolAsync("describe_schema", new Dictionary<string, object?> { ["database"] = "default" }, cancellationToken: Cancel);
        Assert.NotEqual(true, result.IsError);
    }

    // covers: AC-24
    [Fact]
    public async Task A_client_with_dynamic_registration_discovers_signs_in_and_calls_a_tool()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel);
        var seen = new List<string>();

        await using var mcp = await ConnectAsync(host, OrvanoAppFactory.TestPublicUrl, new ClientOAuthOptions
        {
            RedirectUri = new Uri(RedirectUri),
            DynamicClientRegistration = new DynamicClientRegistrationOptions { ClientName = "C# MCP client" },
            AuthorizationCallbackHandler = Browser(host, developer, project, seen),
        });
        await ListAndCallAsync(mcp);

        var authorize = QueryOf(Assert.Single(seen));
        Assert.Equal("S256", authorize["code_challenge_method"]);
        Assert.Equal(OrvanoAppFactory.TestPublicUrl + "/mcp", authorize["resource"]);
        Assert.Equal(["registered C# MCP client"], await ColumnAsync(owner, "SELECT kind || ' ' || name FROM ai.oauth_clients", Cancel));
        Assert.Equal(["C# MCP client database.read"],
            await ColumnAsync(owner, "SELECT c.name || ' ' || array_to_string(t.scopes, ',') FROM ai.agent_tokens t JOIN ai.oauth_clients c ON c.id = t.oauth_client_id", Cancel));
    }

    // covers: AC-24
    [Fact]
    public async Task A_client_with_a_metadata_document_signs_in_and_calls_a_tool()
    {
        const string Origin = "https://localhost";
        await using var stub = new TlsDocumentServer();
        var clientId = stub.Url("/mcp-client.json");
        stub.Document = $$"""{"client_id":"{{clientId}}","client_name":"Stub client","redirect_uris":["{{RedirectUri}}"]}""";
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string>
        {
            ["Api:PublicUrl"] = Origin,
            ["Ai:OAuth:AllowLocalClientMetadata"] = "true",
        }, services => services.AddSingleton(new ClientMetadataTrust(stub.Trusts)));
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        await using var mcp = await ConnectAsync(host, Origin, new ClientOAuthOptions
        {
            RedirectUri = new Uri(RedirectUri),
            ClientMetadataDocumentUri = new Uri(clientId),
            AuthorizationCallbackHandler = Browser(host, admin, project, []),
        });
        await ListAndCallAsync(mcp);

        Assert.Equal(1, stub.Requests);
        Assert.Equal(["metadata_document Stub client"], await ColumnAsync(owner, "SELECT kind || ' ' || name FROM ai.oauth_clients", Cancel));
        Assert.Equal(["1"], await ColumnAsync(owner, "SELECT count(*)::text FROM ai.agent_tokens WHERE oauth_client_id IS NOT NULL AND revoked_at IS NULL", Cancel));
    }
}
