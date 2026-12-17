using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Ai.OAuth;
using static Orvano.IntegrationTests.AuthTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// The MCP client's side of spec 0063: register, authorize (the cookie the browser keeps), the person's answer in the
/// console, and the code exchange.
/// </summary>
public static class AgentOAuthTestSupport
{
    public const string AuthCookie = "__Host-orvano_agent_auth";
    public const string RedirectUri = "http://127.0.0.1:33418/callback";

    /// <summary>A PKCE pair: a 43 character verifier and its S256 challenge.</summary>
    public static (string Verifier, string Challenge) Pkce()
    {
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        return (verifier, WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
    }

    /// <summary>Registers a client and answers its <c>client_id</c>.</summary>
    public static async Task<string> RegisterAsync(this HttpClient client, CancellationToken cancellationToken, string name = "Claude Code", string redirectUri = RedirectUri)
    {
        using var response = await client.PostAsJsonAsync("/oauth/register", new { client_name = name, redirect_uris = new[] { redirectUri } }, cancellationToken);
        var body = await JsonAsync(response, HttpStatusCode.Created, cancellationToken);
        return body.GetProperty("client_id").GetString()!;
    }

    /// <summary>The <c>/oauth/authorize</c> link a client opens.</summary>
    public static string AuthorizeUrl(string clientId, string challenge, string? state = "s-1", string? scope = "database.read database.write",
        string redirectUri = RedirectUri, string? resource = null)
    {
        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["state"] = state,
            ["scope"] = scope,
            ["resource"] = resource,
        };
        return QueryHelpers.AddQueryString("/oauth/authorize", query.Where(p => p.Value is not null)!);
    }

    /// <summary>Opens the authorize link as a browser would and answers the cookie's handle (asserting the redirect to the console).</summary>
    public static async Task<string> AuthorizeAsync(this HttpClient client, string url, CancellationToken cancellationToken, string origin = OrvanoAppFactory.TestPublicUrl)
    {
        using var response = await client.GetAsync(url, cancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(origin + "/console/authorize/", response.Headers.Location?.ToString());
        return HandleOf(response) ?? throw new InvalidOperationException("The authorize answer set no request cookie.");
    }

    /// <summary>The request cookie's value in a response, or <see langword="null"/>.</summary>
    public static string? HandleOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.Where(v => v.StartsWith(AuthCookie + "=", StringComparison.Ordinal)).Select(v => v[(AuthCookie.Length + 1)..v.IndexOf(';', StringComparison.Ordinal)]).SingleOrDefault()
            : null;

    /// <summary>A console request with the session and the browser's sign in request cookie.</summary>
    public static HttpRequestMessage Consent(HttpMethod method, string path, TestSession? session, string? handle, string? project = null, object? json = null)
    {
        var request = Request(method, path, session, json);
        var cookies = new List<string>();
        if (request.Headers.TryGetValues("Cookie", out var existing))
        {
            cookies.AddRange(existing);
            request.Headers.Remove("Cookie");
        }

        if (handle is not null)
        {
            cookies.Add($"{AuthCookie}={handle}");
        }

        if (cookies.Count > 0)
        {
            request.Headers.Add("Cookie", string.Join("; ", cookies));
        }

        if (project is not null)
        {
            request.Headers.Add("Orvano-Project", project);
        }

        return request;
    }

    /// <summary>
    /// The <c>request_tag</c> of the request with <paramref name="handle"/> on <paramref name="host"/> (spec 0097,
    /// SR-02), computed as the server does, so a test can approve a request that <c>agent_authorization.get</c> no
    /// longer answers (decided or expired).
    /// </summary>
    public static string TagOf(OrvanoAppFactory host, string handle) =>
        OAuthSecrets.ConsentTag(host.Services.GetRequiredService<IKeyedHash>(), OAuthSecrets.HashOf(handle) ?? throw new ArgumentException("Not a handle.", nameof(handle)));

    /// <summary>An approve body: <paramref name="grant"/> with the <c>request_tag</c> of <paramref name="handle"/>.</summary>
    public static JsonObject Tagged(OrvanoAppFactory host, string handle, object grant)
    {
        var body = JsonSerializer.SerializeToNode(grant)!.AsObject();
        body["request_tag"] = TagOf(host, handle);
        return body;
    }

    /// <summary>
    /// Approves the browser's request in <paramref name="project"/> as the console page does (it reads the request,
    /// then approves with its <c>request_tag</c>) and answers <c>redirect_to</c>.
    /// </summary>
    public static async Task<string> ApproveAsync(this HttpClient client, TestSession session, string handle, string project, CancellationToken cancellationToken,
        string name = "Claude Code", string[]? scopes = null, long? expiresInSeconds = null)
    {
        string tag;
        using (var read = await client.SendAsync(Consent(HttpMethod.Get, "/v1/agent_authorization", session, handle), cancellationToken))
        {
            tag = (await JsonAsync(read, HttpStatusCode.OK, cancellationToken)).GetProperty("request_tag").GetString()!;
        }

        using var request = Consent(HttpMethod.Post, "/v1/agent_authorization/approve", session, handle, project,
            new { request_tag = tag, name, scopes = scopes ?? ["database.read", "database.write"], expires_in_seconds = expiresInSeconds });
        using var response = await client.SendAsync(request, cancellationToken);
        var body = await JsonAsync(response, HttpStatusCode.OK, cancellationToken);
        Assert.Equal("approved", body.GetProperty("status").GetString());
        return body.GetProperty("redirect_to").GetString()!;
    }

    /// <summary>The query parameters of a redirect URI the client received.</summary>
    public static Dictionary<string, string> QueryOf(string redirect) =>
        QueryHelpers.ParseQuery(new Uri(redirect).Query).ToDictionary(p => p.Key, p => p.Value.ToString(), StringComparer.Ordinal);

    /// <summary>The token request; the answer as it came.</summary>
    public static Task<HttpResponseMessage> ExchangeAsync(this HttpClient client, string clientId, string code, string verifier, CancellationToken cancellationToken,
        string? redirectUri = RedirectUri, IReadOnlyDictionary<string, string>? more = null)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = clientId,
            ["code_verifier"] = verifier,
        };
        if (redirectUri is not null)
        {
            form["redirect_uri"] = redirectUri;
        }

        foreach (var (key, value) in more ?? new Dictionary<string, string>())
        {
            form[key] = value;
        }

        return client.PostAsync("/oauth/token", new FormUrlEncodedContent(form), cancellationToken);
    }

    /// <summary>Register, authorize and approve: answers the client, the code and its verifier, ready to exchange.</summary>
    public static async Task<(string ClientId, string Code, string Verifier)> ApprovedCodeAsync(this HttpClient client, TestSession session, string project,
        CancellationToken cancellationToken, string? clientId = null, long? expiresInSeconds = null)
    {
        clientId ??= await client.RegisterAsync(cancellationToken);
        var (verifier, challenge) = Pkce();
        var handle = await client.AuthorizeAsync(AuthorizeUrl(clientId, challenge), cancellationToken);
        var redirect = await client.ApproveAsync(session, handle, project, cancellationToken, expiresInSeconds: expiresInSeconds);
        return (clientId, QueryOf(redirect)["code"], verifier);
    }

    /// <summary>Register and authorize: answers the client and the browser's handle.</summary>
    public static async Task<(string ClientId, string Handle)> PendingAsync(this HttpClient client, CancellationToken cancellationToken)
    {
        var clientId = await client.RegisterAsync(cancellationToken);
        var (_, challenge) = Pkce();
        return (clientId, await client.AuthorizeAsync(AuthorizeUrl(clientId, challenge), cancellationToken));
    }

    /// <summary>The whole sign in: register, authorize, approve as <paramref name="session"/>, exchange. Answers the client and the token answer.</summary>
    public static async Task<(string ClientId, JsonElement Token)> SignInAgentAsync(this HttpClient client, TestSession session, string project, CancellationToken cancellationToken)
    {
        var clientId = await client.RegisterAsync(cancellationToken);
        var (verifier, challenge) = Pkce();
        var handle = await client.AuthorizeAsync(AuthorizeUrl(clientId, challenge), cancellationToken);
        var redirect = await client.ApproveAsync(session, handle, project, cancellationToken);
        using var response = await client.ExchangeAsync(clientId, QueryOf(redirect)["code"], verifier, cancellationToken);
        return (clientId, await JsonAsync(response, HttpStatusCode.OK, cancellationToken));
    }
}
