using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Orvano.Modules.Ai.OAuth;

namespace Orvano.UnitTests;

/// <summary>The pure rules of spec 0063: redirect URIs (AC-6), PKCE and secrets, client names, the CIMD URL form (AC-4), state and resource (AC-8).</summary>
public sealed class AgentOAuthUnitTests
{
    // covers: AC-6
    [Theory]
    [InlineData("https://app.example.com/callback")]
    [InlineData("https://app.example.com/cb?x=1")]
    [InlineData("http://localhost/callback")]
    [InlineData("http://localhost:33418/callback")]
    [InlineData("http://127.0.0.1:8080/cb")]
    [InlineData("http://[::1]:9000/cb")]
    [InlineData("cursor://anysphere.cursor-retrieval/oauth/callback")]
    [InlineData("com.example.app:/oauth")]
    public void Valid_redirect_uris(string uri) => Assert.True(RedirectUris.IsValid(uri));

    // covers: AC-6
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/callback")]
    [InlineData("http://app.example.com/callback")]
    [InlineData("http://localhost.example.com/callback")]
    [InlineData("https://app.example.com/callback#frag")]
    [InlineData("https://user:pw@app.example.com/callback")]
    [InlineData("javascript:alert(1)")]
    [InlineData("data:text/html,hi")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ws://localhost/x")]
    [InlineData("intent://x")]
    [InlineData("Cursor://upper/case")]
    public void Refused_redirect_uris(string? uri) => Assert.False(RedirectUris.IsValid(uri));

    // covers: AC-6
    [Fact]
    public void A_redirect_uri_over_2000_characters_is_refused() =>
        Assert.False(RedirectUris.IsValid("https://app.example.com/" + new string('a', 2000)));

    // covers: AC-6
    [Theory]
    [InlineData("https://app.example.com/cb", "https://app.example.com/cb", true)]
    [InlineData("https://app.example.com/cb", "https://APP.example.com/cb", false)]
    [InlineData("https://app.example.com/cb/", "https://app.example.com/cb", false)]
    [InlineData("https://app.example.com:8443/cb", "https://app.example.com/cb", false)]
    [InlineData("http://localhost:5555/cb", "http://localhost/cb", true)]
    [InlineData("http://localhost:5555/cb", "http://localhost:4444/cb", true)]
    [InlineData("http://127.0.0.1:5555/cb", "http://127.0.0.1/cb", true)]
    [InlineData("http://[::1]:5555/cb", "http://[::1]:1/cb", true)]
    [InlineData("http://127.0.0.1:5555/cb", "http://localhost/cb", false)]
    [InlineData("http://localhost/cb", "http://localhost:4444/cb", false)]
    [InlineData("http://localhost:5555/other", "http://localhost/cb", false)]
    [InlineData("http://localhost:5555/cb?a=1", "http://localhost/cb", false)]
    [InlineData("http://localhost:0/cb", "http://localhost/cb", false)]
    [InlineData("http://localhost:70000/cb", "http://localhost/cb", false)]
    [InlineData("cursor://x/cb", "cursor://x/cb", true)]
    public void Redirect_uris_match_exactly_but_for_the_loopback_port(string sent, string registered, bool matches) =>
        Assert.Equal(matches, RedirectUris.Matches(sent, registered));

    // covers: AC-8
    [Theory]
    [InlineData("https://app.example.com/cb", "https://app.example.com/cb?code=c&state=s")]
    [InlineData("https://app.example.com/cb?x=1", "https://app.example.com/cb?x=1&code=c&state=s")]
    public void Answers_are_appended_with_the_right_separator(string uri, string expected) =>
        Assert.Equal(expected, RedirectUris.Append(uri, [("code", "c"), ("state", "s"), ("iss", null)]));

    // covers: AC-10
    [Theory]
    [InlineData("https://app.example.com/cb", "https://app.example.com")]
    [InlineData("https://app.example.com:8443/cb", "https://app.example.com:8443")]
    [InlineData("http://127.0.0.1:33418/cb", "http://127.0.0.1:33418")]
    [InlineData("https://bücher.example/cb", "https://xn--bcher-kva.example")]
    [InlineData("cursor://anysphere.cursor-retrieval/oauth/callback", "cursor:")]
    public void Redirect_origins_are_shown_in_ascii(string uri, string origin) => Assert.Equal(origin, RedirectUris.OriginOf(uri));

    // covers: AC-8, AC-15
    [Fact]
    public void Pkce_values_and_s256()
    {
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        Assert.True(OAuthSecrets.IsPkceValue(verifier));
        Assert.True(OAuthSecrets.IsPkceValue(new string('~', 128)));
        Assert.False(OAuthSecrets.IsPkceValue(new string('a', 42)));
        Assert.False(OAuthSecrets.IsPkceValue(new string('a', 129)));
        Assert.False(OAuthSecrets.IsPkceValue(new string('a', 42) + "+"));
        Assert.False(OAuthSecrets.IsPkceValue(null));
        Assert.True(OAuthSecrets.VerifierMatches(verifier, challenge));
        Assert.False(OAuthSecrets.VerifierMatches(verifier + "a", challenge));
        Assert.False(OAuthSecrets.VerifierMatches(verifier, verifier));
    }

    // covers: AC-9, AC-10
    [Fact]
    public void A_handle_is_43_base64url_characters_and_only_that_form_is_hashed()
    {
        var (value, hash) = OAuthSecrets.New();
        Assert.Equal(43, value.Length);
        Assert.Equal(hash, OAuthSecrets.HashOf(value));
        Assert.Null(OAuthSecrets.HashOf(value[..42]));
        Assert.Null(OAuthSecrets.HashOf(value[..42] + "="));
        Assert.Null(OAuthSecrets.HashOf(null));
        Assert.NotEqual(value, OAuthSecrets.New().Value);
    }

    // covers: AC-7, AC-15
    [Fact]
    public void Limit_keys_are_the_ipv4_address_or_the_ipv6_slash_64()
    {
        Assert.Equal(IPAddress.Parse("203.0.113.7"), OAuthSecrets.LimitKey(IPAddress.Parse("203.0.113.7")));
        Assert.Equal(IPAddress.Parse("203.0.113.7"), OAuthSecrets.LimitKey(IPAddress.Parse("::ffff:203.0.113.7")));
        Assert.Equal(OAuthSecrets.LimitKey(IPAddress.Parse("2001:db8:1:2::1")), OAuthSecrets.LimitKey(IPAddress.Parse("2001:db8:1:2:ffff::9")));
        Assert.NotEqual(OAuthSecrets.LimitKey(IPAddress.Parse("2001:db8:1:2::1")), OAuthSecrets.LimitKey(IPAddress.Parse("2001:db8:1:3::1")));
    }

    // covers: AC-4, AC-5
    [Theory]
    [InlineData("  Claude Code  ", "Claude Code")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("Evil\u202Eedoc", null)]
    [InlineData("Line\nBreak", null)]
    [InlineData("Para\u2029graph", null)]
    [InlineData("Zero\u200Bwidth", null)]
    public void Client_names(string given, string? expected) => Assert.Equal(expected, ClientNames.Clean(given));

    // covers: AC-4
    [Fact]
    public void A_client_name_holds_at_most_200_characters()
    {
        Assert.NotNull(ClientNames.Clean(new string('a', 200)));
        Assert.Null(ClientNames.Clean(new string('a', 201)));
    }

    // covers: AC-4
    [Theory]
    [InlineData("https://app.example.com/oauth/client.json", false, true)]
    [InlineData("HTTPS://app.example.com/client", false, true)]
    [InlineData("http://localhost:9999/client.json", false, false)]
    [InlineData("http://localhost:9999/client.json", true, true)]
    [InlineData("https://app.example.com/", false, false)]
    [InlineData("https://app.example.com", false, false)]
    [InlineData("https://app.example.com/client?x=1", false, false)]
    [InlineData("https://app.example.com/client#x", false, false)]
    [InlineData("https://user@app.example.com/client", false, false)]
    [InlineData("https://app.example.com/a/../client", false, false)]
    [InlineData("https://app.example.com/a/%2e%2e/client", false, false)]
    [InlineData("https://app.example.com/./client", false, false)]
    [InlineData("oac_0000000000000000000000000", false, false)]
    public void Metadata_document_urls(string clientId, bool allowLocal, bool valid) =>
        Assert.Equal(valid, ClientMetadataFetcher.IsMetadataUrl(clientId, allowLocal));

    // covers: AC-4
    [Fact]
    public void A_metadata_url_holds_at_most_512_characters()
    {
        var url = "https://app.example.com/" + new string('a', 488);
        Assert.Equal(512, url.Length);
        Assert.True(ClientMetadataFetcher.IsMetadataUrl(url, false));
        Assert.False(ClientMetadataFetcher.IsMetadataUrl(url + "a", false));
    }

    // covers: AC-4
    [Fact]
    public void Metadata_documents_follow_the_rules()
    {
        const string Url = "https://app.example.com/client.json";
        static byte[] Doc(string json) => Encoding.UTF8.GetBytes(json);
        var ok = ClientMetadataFetcher.Parse(Doc($$"""{"client_id":"{{Url}}","client_name":"Cursor","redirect_uris":["cursor://x/cb"],"token_endpoint_auth_method":"none"}"""), Url);
        Assert.Equal("Cursor", ok?.Name);
        Assert.Null(ClientMetadataFetcher.Parse(Doc($$"""{"client_id":"{{Url}}/","client_name":"Cursor","redirect_uris":["cursor://x/cb"]}"""), Url));
        Assert.Null(ClientMetadataFetcher.Parse(Doc($$"""{"client_id":"{{Url}}","redirect_uris":["cursor://x/cb"]}"""), Url));
        Assert.Null(ClientMetadataFetcher.Parse(Doc($$"""{"client_id":"{{Url}}","client_name":"Cursor","redirect_uris":[]}"""), Url));
        Assert.Null(ClientMetadataFetcher.Parse(Doc($$"""{"client_id":"{{Url}}","client_name":"Cursor","redirect_uris":["javascript:x"]}"""), Url));
        Assert.Null(ClientMetadataFetcher.Parse(Doc($$"""{"client_id":"{{Url}}","client_name":"Cursor","redirect_uris":["cursor://x/cb"],"token_endpoint_auth_method":"private_key_jwt"}"""), Url));
        Assert.Null(ClientMetadataFetcher.Parse(Doc($$"""{"client_id":"{{Url}}","client_name":"Cursor","redirect_uris":["cursor://x/cb"],"grant_types":["client_credentials"]}"""), Url));
        Assert.Null(ClientMetadataFetcher.Parse(Doc("[]"), Url));
        Assert.Null(ClientMetadataFetcher.Parse(Doc("not json"), Url));
    }

    // covers: AC-5
    [Fact]
    public void Registration_is_lenient_but_needs_redirect_uris()
    {
        static byte[] Doc(string json) => Encoding.UTF8.GetBytes(json);
        var ok = RegisterEndpoint.Parse(Doc("""{"redirect_uris":["http://127.0.0.1/cb"],"token_endpoint_auth_method":"client_secret_basic","grant_types":["authorization_code","refresh_token"],"application_type":"native"}"""));
        Assert.Null(ok.Error);
        Assert.Equal(ClientNames.Unnamed, ok.Name);
        Assert.Equal("invalid_redirect_uri", RegisterEndpoint.Parse(Doc("""{"client_name":"x"}""")).Error);
        Assert.Equal("invalid_redirect_uri", RegisterEndpoint.Parse(Doc("""{"redirect_uris":["http://evil.example/cb"]}""")).Error);
        Assert.Equal("invalid_redirect_uri", RegisterEndpoint.Parse(Doc($$"""{"redirect_uris":[{{string.Join(',', Enumerable.Range(0, 11).Select(i => $"\"http://localhost/{i}\""))}}]}""")).Error);
        Assert.Equal("invalid_client_metadata", RegisterEndpoint.Parse(Doc("""{"redirect_uris":["http://localhost/cb"],"grant_types":["client_credentials"]}""")).Error);
        Assert.Equal("invalid_client_metadata", RegisterEndpoint.Parse(Doc("""{"redirect_uris":["http://localhost/cb"],"response_types":["token"]}""")).Error);
        Assert.Equal("invalid_client_metadata", RegisterEndpoint.Parse(Doc("[1]")).Error);
        Assert.Equal("invalid_client_metadata", RegisterEndpoint.Parse(Doc("{")).Error);
    }

    // covers: AC-8
    [Theory]
    [InlineData("abc", true)]
    [InlineData("a b", false)]
    [InlineData("", false)]
    [InlineData("é", false)]
    public void State_values(string state, bool valid) => Assert.Equal(valid, AuthorizeEndpoint.IsValidState(state));

    // covers: AC-8
    [Fact]
    public void State_holds_at_most_2048_characters()
    {
        Assert.True(AuthorizeEndpoint.IsValidState(new string('x', 2048)));
        Assert.False(AuthorizeEndpoint.IsValidState(new string('x', 2049)));
    }

    // covers: AC-8, AC-15
    [Theory]
    [InlineData("https://orvano.test", true)]
    [InlineData("https://orvano.test/", true)]
    [InlineData("https://orvano.test/mcp", true)]
    [InlineData("https://orvano.test/mcp/", true)]
    [InlineData("HTTPS://ORVANO.TEST/mcp", true)]
    [InlineData("https://orvano.test/MCP", false)]
    [InlineData("https://orvano.test/v1", false)]
    [InlineData("https://other.test/mcp", false)]
    [InlineData("https://orvano.test.evil/mcp", false)]
    public void Resources(string sent, bool matches) => Assert.Equal(matches, AuthorizeEndpoint.ResourceMatches(sent, "https://orvano.test"));
}
