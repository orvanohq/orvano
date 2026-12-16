using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Orvano.SdkTestServer;

/// <summary>What the SDK tests need from one provisioned server (spec 0020, "Test server file").</summary>
internal sealed record Provisioned(string Project, string ServerKey, string ForwardingKey);

/// <summary>
/// Provisions a fresh instance through the public API, as the smoke test does (spec 0020, "Test server, step by step",
/// step 5): claim it, wait for the admin member, create a project, register the web platform, point SMTP at Mailpit and
/// create a server key holding every scope.
/// </summary>
internal sealed partial class Provisioner(Uri host, string root) : IDisposable
{
    public const string AdminEmail = "admin@sdk-tests.localhost";
    public const string PlatformOrigin = "http://app.localhost";

    /// <summary>Spec 0025: the identifier of the test project's ios and android platforms, and so its app scheme.</summary>
    public const string AppScheme = "com.orvano.example";

    /// <summary>
    /// Spec 0041: the bucket the SDK suites upload to with the server key. The suites share it, so each uses unique file
    /// names and never counts the whole list.
    /// </summary>
    public const string Bucket = "sdk-files";

    /// <summary>Spec 0025: the Google iOS client ID the test project accepts as a native audience.</summary>
    public const string GoogleIosClientId = "stub-ios-client.apps.example.com";

    private readonly HttpClient _client = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
    {
        BaseAddress = host,
        Timeout = TimeSpan.FromSeconds(30),
    };

    private string? _cookie;
    private string? _csrf;

    public async Task ClaimAsync(string setupToken, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, "/v1/setup/claim", new JsonObject
        {
            ["setup_token"] = setupToken,
            ["email"] = AdminEmail,
            ["name"] = "SDK tests",
            ["password"] = NewPassword(),
            ["organization_name"] = "SDK tests",
        }, null, cancellationToken);
        await ExpectAsync(response, HttpStatusCode.Created, "POST /v1/setup/claim");

        // A .NET cookie container drops a Secure cookie over http, so read the session cookie by hand.
        var cookie = response.Headers.TryGetValues("Set-Cookie", out var values)
            ? values.Select(v => SessionCookie().Match(v)).FirstOrDefault(m => m.Success)
            : null;
        _cookie = cookie?.Groups[1].Value ?? throw new InvalidOperationException("The claim set no __Host-orvano_session cookie.");
    }

    public async Task WaitForAdminAsync(TimeSpan limit, CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + limit;
        while (true)
        {
            using var response = await SendAsync(HttpMethod.Get, "/v1/account/session", null, null, cancellationToken);
            await ExpectAsync(response, HttpStatusCode.OK, "GET /v1/account/session");
            var session = await response.Content.ReadFromJsonAsync<JsonObject>(cancellationToken)
                ?? throw new InvalidOperationException("GET /v1/account/session answered no body.");
            if ((string?)session["access"] == "member" && (string?)session["role"] == "admin")
            {
                _csrf = (string?)session["csrf_token"] ?? throw new InvalidOperationException("The session has no csrf_token.");
                return;
            }

            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"The admin member did not appear within {limit.TotalSeconds} seconds.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }
    }

    public async Task<Provisioned> CreateProjectAsync(int smtpPort, CancellationToken cancellationToken)
    {
        using var created = await SendAsync(HttpMethod.Post, "/v1/projects", new JsonObject { ["name"] = "sdk-tests" }, null, cancellationToken);
        await ExpectAsync(created, HttpStatusCode.Created, "POST /v1/projects");
        var project = (string?)(await created.Content.ReadFromJsonAsync<JsonObject>(cancellationToken))?["id"]
            ?? throw new InvalidOperationException("POST /v1/projects answered no id.");

        using (var platform = await SendAsync(HttpMethod.Post, "/v1/platforms", new JsonObject
        {
            ["type"] = "web",
            ["name"] = "SDK tests",
            ["identifier"] = PlatformOrigin,
        }, project, cancellationToken))
        {
            await ExpectAsync(platform, HttpStatusCode.Created, "POST /v1/platforms");
        }

        // Spec 0025: the sample app's ios and android platforms, whose identifier is its app scheme.
        foreach (var type in new[] { "ios", "android" })
        {
            using var mobile = await SendAsync(HttpMethod.Post, "/v1/platforms", new JsonObject
            {
                ["type"] = type,
                ["name"] = $"SDK tests {type}",
                ["identifier"] = AppScheme,
            }, project, cancellationToken);
            await ExpectAsync(mobile, HttpStatusCode.Created, "POST /v1/platforms");
        }

        using (var smtp = await SendAsync(HttpMethod.Patch, "/v1/email/smtp", new JsonObject
        {
            ["host"] = "127.0.0.1",
            ["port"] = smtpPort,
            ["security"] = "none",
            ["from_address"] = "auth@sdk-tests.localhost",
            ["from_name"] = "Orvano SDK tests",
        }, project, cancellationToken))
        {
            await ExpectAsync(smtp, HttpStatusCode.OK, "PATCH /v1/email/smtp");
        }

        // Spec 0032: a table notes the SDK suites read and write rows of, as a signed in user. Spec 0094, AC-25: the
        // same table in a second database, analytics, made through the management API with the member session (never
        // the SDK under test), so every suite reads and writes rows of a database other than default.
        using (var database = await SendAsync(HttpMethod.Post, "/v1/db/databases", new JsonObject { ["name"] = AnalyticsDatabase }, project, cancellationToken))
        {
            await ExpectAsync(database, HttpStatusCode.Created, "POST /v1/db/databases");
        }

        foreach (var name in (string[])["default", AnalyticsDatabase])
        {
            await MigrateAsync(project, name, NotesOperations(), cancellationToken);
        }

        // Spec 0026: the forwarding scope stands alone, so it gets its own key.
        var scopes = ReadScopes().Where(s => s != ForwardScope).ToArray();
        var secret = await CreateKeyAsync(project, "SDK tests", scopes, cancellationToken);
        var forwarding = await CreateKeyAsync(project, "SDK tests forwarding", [ForwardScope], cancellationToken);
        return new Provisioned(project, secret, forwarding);
    }

    /// <summary>Creates <see cref="Bucket"/> in <paramref name="project"/> as the admin, through the public API (spec 0041).</summary>
    public async Task CreateBucketAsync(string project, CancellationToken cancellationToken)
    {
        using var bucket = await SendAsync(HttpMethod.Post, "/v1/storage/buckets", new JsonObject { ["name"] = Bucket }, project, cancellationToken);
        await ExpectAsync(bucket, HttpStatusCode.Created, "POST /v1/storage/buckets");
    }

    /// <summary>
    /// Mints a CLI login the way <c>orvano login</c> does (spec 0031): start, approve as the admin, exchange. The CLI
    /// integration suite signs in with it through <c>orvano login --token</c>.
    /// </summary>
    public async Task<string> MintCliTokenAsync(CancellationToken cancellationToken)
    {
        using var started = await SendAsync(HttpMethod.Post, "/v1/account/cli_logins", new JsonObject { ["client_name"] = "SDK tests" }, null, cancellationToken);
        await ExpectAsync(started, HttpStatusCode.OK, "POST /v1/account/cli_logins");
        var start = await started.Content.ReadFromJsonAsync<JsonObject>(cancellationToken)
            ?? throw new InvalidOperationException("POST /v1/account/cli_logins answered no body.");
        var userCode = (string?)start["user_code"] ?? throw new InvalidOperationException("The CLI sign in has no user_code.");

        using (var approved = await SendAsync(HttpMethod.Post, $"/v1/account/cli_logins/{userCode}/approve", null, null, cancellationToken))
        {
            await ExpectAsync(approved, HttpStatusCode.OK, $"POST /v1/account/cli_logins/{userCode}/approve");
        }

        using var exchanged = await SendAsync(HttpMethod.Post, "/v1/account/cli_logins/exchange", new JsonObject { ["device_code"] = (string?)start["device_code"] }, null, cancellationToken);
        await ExpectAsync(exchanged, HttpStatusCode.OK, "POST /v1/account/cli_logins/exchange");
        return (string?)(await exchanged.Content.ReadFromJsonAsync<JsonObject>(cancellationToken))?["token"]
            ?? throw new InvalidOperationException("The exchange answered no token.");
    }

    /// <summary>The second database every SDK suite uses beside <c>default</c> (spec 0094, AC-25).</summary>
    public const string AnalyticsDatabase = "analytics";

    // The table notes: owner read, update and delete, any signed in user creates.
    private static JsonArray NotesOperations() => new(
            new JsonObject { ["type"] = "create_table", ["table"] = "notes" },
            new JsonObject { ["type"] = "add_column", ["table"] = "notes", ["column"] = "title", ["column_type"] = "text", ["required"] = true },
            new JsonObject { ["type"] = "add_column", ["table"] = "notes", ["column"] = "done", ["column_type"] = "boolean", ["default"] = false },
            new JsonObject
            {
                ["type"] = "set_rules",
                ["table"] = "notes",
                ["rules"] = new JsonObject
                {
                    ["read"] = new JsonArray("owner"),
                    ["create"] = new JsonArray("users"),
                    ["update"] = new JsonArray("owner"),
                    ["delete"] = new JsonArray("owner"),
                },
            });

    private async Task MigrateAsync(string project, string database, JsonArray operations, CancellationToken cancellationToken)
    {
        var path = $"/v1/db/{database}/migrations";
        using var planned = await SendAsync(HttpMethod.Post, path, new JsonObject { ["description"] = "sdk_tests_notes", ["operations"] = operations }, project, cancellationToken);
        await ExpectAsync(planned, HttpStatusCode.Created, "POST " + path);
        var id = (string?)(await planned.Content.ReadFromJsonAsync<JsonObject>(cancellationToken))?["id"]
            ?? throw new InvalidOperationException($"POST {path} answered no id.");
        using var applied = await SendAsync(HttpMethod.Post, $"{path}/{id}/apply", new JsonObject(), project, cancellationToken);
        await ExpectAsync(applied, HttpStatusCode.OK, $"POST {path}/{id}/apply");
    }

    /// <summary>
    /// Spec 0033: issues an agent token for <paramref name="project"/> as the admin, holding <paramref name="scopes"/>,
    /// for a day. The SDK suites read its own token and audit events with one; the CLI suite logs in with another.
    /// </summary>
    public async Task<string> IssueAgentTokenAsync(string project, string name, string[] scopes, CancellationToken cancellationToken)
    {
        var list = new JsonArray([.. scopes.Select(s => (JsonNode)JsonValue.Create(s))]);
        using var token = await SendAsync(HttpMethod.Post, "/v1/agent_tokens", new JsonObject
        {
            ["name"] = name,
            ["scopes"] = list,
            ["expires_in_seconds"] = 86_400,
        }, project, cancellationToken);
        await ExpectAsync(token, HttpStatusCode.Created, "POST /v1/agent_tokens");
        return (string?)(await token.Content.ReadFromJsonAsync<JsonObject>(cancellationToken))?["token"]
            ?? throw new InvalidOperationException("POST /v1/agent_tokens answered no token.");
    }

    private const string ForwardScope = "auth.forward_client_ip";

    private async Task<string> CreateKeyAsync(string project, string name, string[] scopes, CancellationToken cancellationToken)
    {
        var list = new JsonArray([.. scopes.Select(s => (JsonNode)JsonValue.Create(s))]);
        using var key = await SendAsync(HttpMethod.Post, "/v1/api_keys", new JsonObject { ["name"] = name, ["scopes"] = list }, project, cancellationToken);
        await ExpectAsync(key, HttpStatusCode.Created, "POST /v1/api_keys");
        return (string?)(await key.Content.ReadFromJsonAsync<JsonObject>(cancellationToken))?["secret"]
            ?? throw new InvalidOperationException("POST /v1/api_keys answered no secret.");
    }

    /// <summary>Saves the stub's Google and Apple clients in <paramref name="project"/> (spec 0022), with spec 0025's native client IDs.</summary>
    public async Task SaveOAuthProvidersAsync(string project, OidcStub.OidcStub stub, CancellationToken cancellationToken)
    {
        using (var google = await SendAsync(HttpMethod.Patch, "/v1/oauth_providers/google", new JsonObject
        {
            ["client_id"] = stub.GoogleClientId,
            ["client_secret"] = stub.GoogleClientSecret,
            ["native_client_ids"] = new JsonArray(GoogleIosClientId),
        }, project, cancellationToken))
        {
            await ExpectAsync(google, HttpStatusCode.OK, "PATCH /v1/oauth_providers/google");
        }

        using var apple = await SendAsync(HttpMethod.Patch, "/v1/oauth_providers/apple", new JsonObject
        {
            ["client_id"] = stub.AppleClientId,
            ["apple_team_id"] = stub.AppleTeamId,
            ["apple_key_id"] = stub.AppleKeyId,
            ["apple_private_key"] = stub.ApplePrivateKeyPem,
            ["native_client_ids"] = new JsonArray(AppScheme),
        }, project, cancellationToken);
        await ExpectAsync(apple, HttpStatusCode.OK, "PATCH /v1/oauth_providers/apple");
    }

    public void Dispose() => _client.Dispose();

    /// <summary>Every value of the scopes enum of the create key request in <c>contract/openapi.json</c>.</summary>
    private string[] ReadScopes()
    {
        using var stream = File.OpenRead(Path.Combine(root, "contract", "openapi.json"));
        using var document = JsonDocument.Parse(stream);
        return [.. document.RootElement
            .GetProperty("components").GetProperty("schemas").GetProperty("CreateApiKeyRequest")
            .GetProperty("properties").GetProperty("scopes").GetProperty("items").GetProperty("enum")
            .EnumerateArray().Select(e => e.GetString()!)];
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, JsonObject? body, string? project, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(path, UriKind.Relative));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (method != HttpMethod.Get)
        {
            request.Headers.Add("Origin", host.GetLeftPart(UriPartial.Authority));
        }

        if (_cookie is not null)
        {
            request.Headers.Add("Cookie", $"__Host-orvano_session={_cookie}");
        }

        if (_csrf is not null)
        {
            request.Headers.Add("Orvano-Csrf", _csrf);
        }

        if (project is not null)
        {
            request.Headers.Add("Orvano-Project", project);
        }

        return await _client.SendAsync(request, cancellationToken);
    }

    private static async Task ExpectAsync(HttpResponseMessage response, HttpStatusCode status, string what)
    {
        if (response.StatusCode != status)
        {
            var body = await response.Content.ReadAsStringAsync();
            throw new InvalidOperationException($"{what} answered {(int)response.StatusCode}, not {(int)status}: {body}");
        }
    }

    private static string NewPassword()
    {
        const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        return new string([.. Enumerable.Range(0, 24).Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)])]);
    }

    [GeneratedRegex("__Host-orvano_session=([A-Za-z0-9_-]+)")]
    private static partial Regex SessionCookie();
}
