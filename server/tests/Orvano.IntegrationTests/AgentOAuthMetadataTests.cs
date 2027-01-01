using System.Net;
using System.Text;
using static Orvano.IntegrationTests.AgentOAuthTestSupport;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0063, AC-4: client ID metadata documents, read from a local stub with the local switch on.</summary>
public sealed class AgentOAuthMetadataTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string LocalOrigin = "https://localhost";
    private const string Console = LocalOrigin + "/console/authorize/";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Dictionary<string, string> Local(IReadOnlyDictionary<string, string>? more = null)
    {
        var settings = new Dictionary<string, string>
        {
            ["Api:PublicUrl"] = LocalOrigin,
            ["Ai:OAuth:AllowLocalClientMetadata"] = "true",
            ["Ai:OAuth:MetadataTimeout"] = "00:00:01",
        };
        foreach (var (key, value) in more ?? new Dictionary<string, string>())
        {
            settings[key] = value;
        }

        return settings;
    }

    private static byte[] Document(string clientId, string name = "Cursor", string redirect = RedirectUri, string? extra = null) =>
        Encoding.UTF8.GetBytes($$"""{"client_id":"{{clientId}}","client_name":"{{name}}","redirect_uris":["{{redirect}}"]{{extra}}}""");

    private static void Serve(WebhookReceiver stub, byte[] body, TimeSpan? delay = null) =>
        stub.Next(200, body: body, delay: delay, headers: [("Content-Type", "application/json")]);

    private static async Task<string?> AuthorizeAsync(HttpClient client, string clientId, string? peer = null)
    {
        var (_, challenge) = Pkce();
        using var request = new HttpRequestMessage(HttpMethod.Get, AuthorizeUrl(clientId, challenge));
        if (peer is not null)
        {
            request.Headers.Add(ApiTestHost.PeerHeader, peer);
        }

        using var response = await client.SendAsync(request, Cancel);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!.ToString();
        return location == Console ? null : location.Replace(Console + "#error=", "", StringComparison.Ordinal);
    }

    // covers: AC-4, AC-10
    [Fact]
    public async Task A_valid_document_is_fetched_once_cached_and_fetched_again_after_its_lifetime()
    {
        await using var stub = new WebhookReceiver();
        var (host, owner, admin) = await StartAsync(postgres, Cancel, Local());
        await using var _h = host;
        using var client = host.Client();
        var clientId = stub.Url("/oauth/client.json");

        Serve(stub, Document(clientId));
        Assert.Null(await AuthorizeAsync(client, clientId));
        var fetch = Assert.Single(stub.Requests);
        Assert.StartsWith("GET /oauth/client.json", fetch.RequestLine, StringComparison.Ordinal);
        Assert.Contains(fetch.Headers, h => h.Name.Equals("Accept", StringComparison.OrdinalIgnoreCase) && h.Value == "application/json");
        Assert.DoesNotContain(fetch.Headers, h => h.Name.Equals("traceparent", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(["metadata_document Cursor"], await ColumnAsync(owner, "SELECT kind || ' ' || name FROM ai.oauth_clients", Cancel));

        // Cached: no second fetch.
        var handle = await client.AuthorizeAsync(AuthorizeUrl(clientId, Pkce().Challenge), Cancel, LocalOrigin);
        Assert.Single(stub.Requests);
        using (var read = await client.SendAsync(Consent(HttpMethod.Get, "/v1/agent_authorization", admin, handle), Cancel))
        {
            var body = await JsonAsync(read, HttpStatusCode.OK, Cancel);
            Assert.Equal("metadata_document", body.GetProperty("client").GetProperty("kind").GetString());
            Assert.Equal(clientId, body.GetProperty("client").GetProperty("client_id").GetString());
            Assert.Equal("127.0.0.1", body.GetProperty("client_host").GetString());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, body.GetProperty("client_created_at").ValueKind);
        }

        // Past the cache lifetime it is fetched again and updated.
        await ExecuteAsync(owner, "UPDATE ai.oauth_clients SET metadata_fetched_at = now() - interval '2 hours'", Cancel);
        Serve(stub, Document(clientId, "Cursor Pro"));
        Assert.Null(await AuthorizeAsync(client, clientId));
        Assert.Equal(2, stub.Requests.Count);
        Assert.Equal(["Cursor Pro"], await ColumnAsync(owner, "SELECT name FROM ai.oauth_clients", Cancel));

        // A stale row and a failing fetch: refused, and the row is left as it was.
        await ExecuteAsync(owner, "UPDATE ai.oauth_clients SET metadata_fetched_at = now() - interval '2 hours'", Cancel);
        stub.Next(500);
        Assert.Equal("client_metadata_unavailable", await AuthorizeAsync(client, clientId));
        Assert.Equal(["Cursor Pro"], await ColumnAsync(owner, "SELECT name FROM ai.oauth_clients", Cancel));

        // A redirect URI the document does not list.
        await ExecuteAsync(owner, "UPDATE ai.oauth_clients SET metadata_fetched_at = now()", Cancel);
        var (_, challenge) = Pkce();
        using var wrong = await client.GetAsync(AuthorizeUrl(clientId, challenge, redirectUri: "http://127.0.0.1:1/other"), Cancel);
        Assert.Equal(Console + "#error=invalid_redirect_uri", wrong.Headers.Location?.ToString());
    }

    // covers: AC-4
    [Fact]
    public async Task A_document_that_breaks_a_rule_is_refused()
    {
        await using var stub = new WebhookReceiver();
        var (host, owner, _) = await StartAsync(postgres, Cancel, Local());
        await using var _h = host;
        using var client = host.Client();

        var mismatched = stub.Url("/a.json");
        Serve(stub, Document(mismatched + "x"));
        Assert.Equal("client_metadata_unavailable", await AuthorizeAsync(client, mismatched));

        var big = stub.Url("/b.json");
        Serve(stub, Document(big, extra: $",\"pad\":\"{new string('a', 33 * 1024)}\""));
        Assert.Equal("client_metadata_unavailable", await AuthorizeAsync(client, big));

        var slow = stub.Url("/c.json");
        Serve(stub, Document(slow), TimeSpan.FromSeconds(3));
        Assert.Equal("client_metadata_unavailable", await AuthorizeAsync(client, slow));

        var redirected = stub.Url("/d.json");
        stub.Next(302, location: stub.Url("/a.json"));
        Assert.Equal("client_metadata_unavailable", await AuthorizeAsync(client, redirected));

        var secretClient = stub.Url("/e.json");
        Serve(stub, Document(secretClient, extra: ",\"token_endpoint_auth_method\":\"client_secret_basic\""));
        Assert.Equal("client_metadata_unavailable", await AuthorizeAsync(client, secretClient));

        Assert.Equal("invalid_client", await AuthorizeAsync(client, stub.Url("/f.json?x=1")));
        Assert.Equal("invalid_client", await AuthorizeAsync(client, stub.Url("/")));
        Assert.Empty(await ColumnAsync(owner, "SELECT 1::text FROM ai.oauth_clients", Cancel));
    }

    // covers: AC-4
    [Fact]
    public async Task A_document_cut_off_or_unreadable_is_unavailable_like_any_other_failed_fetch()
    {
        await using var stub = new WebhookReceiver();
        var (host, owner, _) = await StartAsync(postgres, Cancel, Local());
        await using var _h = host;
        using var client = host.Client();

        // The connection closes inside a chunk that promised 255 bytes.
        var cut = stub.Url("/cut.json");
        stub.Next(200, body: "ff\r\n{\"client_id\":"u8.ToArray(), headers: [("Content-Type", "application/json"), ("Transfer-Encoding", "chunked")]);
        Assert.Equal("client_metadata_unavailable", await AuthorizeAsync(client, cut));

        // Half a surrogate pair in an escape: the parser takes it and only reading the name fails.
        var broken = stub.Url("/broken.json");
        Serve(stub, Document(broken, name: "\\ud800"));
        Assert.Equal("client_metadata_unavailable", await AuthorizeAsync(client, broken));

        Assert.Equal(2, stub.Requests.Count);
        Assert.Empty(await ColumnAsync(owner, "SELECT 1::text FROM ai.oauth_clients", Cancel));
    }

    // covers: AC-4
    [Fact]
    public async Task One_address_may_cause_a_bounded_number_of_fetches()
    {
        await using var stub = new WebhookReceiver();
        var (host, _, _) = await StartAsync(postgres, Cancel, Local(new Dictionary<string, string> { ["Ai:OAuth:MetadataFetchesPerAddressPerHour"] = "2" }));
        await using var _h = host;
        using var client = host.Client();

        for (var i = 0; i < 2; i++)
        {
            var url = stub.Url($"/{i}.json");
            Serve(stub, Document(url));
            Assert.Null(await AuthorizeAsync(client, url, "203.0.113.20"));
        }

        Assert.Equal("temporarily_unavailable", await AuthorizeAsync(client, stub.Url("/2.json"), "203.0.113.20"));
        Assert.Equal(2, stub.Requests.Count);

        // A cached document needs no fetch, so the limit does not apply to it.
        Assert.Null(await AuthorizeAsync(client, stub.Url("/0.json"), "203.0.113.20"));
    }

    // covers: AC-4
    [Fact]
    public async Task The_local_switch_needs_a_loopback_public_url()
    {
        await using var factory = ApiTestHost.Create(ApiTestHost.UnreachableDatabase, new Dictionary<string, string> { ["Ai:OAuth:AllowLocalClientMetadata"] = "true" }, withProbes: false);
        var failure = factory.StartupValidationFailure();
        Assert.NotNull(failure);
        Assert.Contains("Ai:OAuth:AllowLocalClientMetadata", failure.Message, StringComparison.Ordinal);
    }
}
