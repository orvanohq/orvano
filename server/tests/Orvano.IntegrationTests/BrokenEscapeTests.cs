using System.Buffers.Text;
using System.Net;
using System.Text;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.SitesTestSupport;
using static Orvano.IntegrationTests.StorageTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// JSON whose escapes are half of a surrogate pair, sent everywhere a caller's JSON is read: each place refuses it as the
/// caller's mistake, and none answers an internal error.
/// </summary>
public sealed class BrokenEscapeTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static string Encoded(string text) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(text));

    [Fact]
    public async Task A_cursor_a_body_metadata_an_environment_and_a_bearer_token_answer_the_callers_mistake()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.StorageProjectAsync(admin);
        var file = (await client.UploadAsync(key, project, Png)).GetProperty("id").GetString();
        var cursor = Encoded("""{"v":1,"f":"\ud800","k":["a"]}""");
        var token = $"{Encoded("""{"alg":"ES256","typ":"JWT","kid":"\ud800"}""")}.{Encoded("{}")}.{Encoded("x")}";

        HttpRequestMessage Site(string body) => Sites(HttpMethod.Post, "", admin, project, content: Json(body));
        HttpRequestMessage Upload(string metadata) => Files(HttpMethod.Post, "photos/files", key, project, content: Form(Png, metadata: metadata));
        HttpRequestMessage Change(string body) => Files(HttpMethod.Patch, $"photos/files/{file}", key, project, content: Json(body));

        (string Name, HttpRequestMessage Request)[] sent =
        [
            ("cursor", Files(HttpMethod.Get, $"photos/files?cursor={cursor}", key, project)),
            ("body name", Site("""{"name":"blog","\ud800":1}""")),
            ("body value", Site("""{"name":"\ud800"}""")),
            ("env value", Site("""{"name":"blog","env_production":{"A":"\ud800"}}""")),
            ("env name", Site("""{"name":"blog","env_production":{"\udc00":"a"}}""")),
            ("upload metadata value", Upload("""{"a":"\ud800"}""")),
            ("upload metadata name", Upload("""{"\udc00":1}""")),
            ("metadata value", Change("""{"metadata":{"a":["\ud800"]}}""")),
            ("metadata name", Change("""{"metadata":{"\udc00":1}}""")),
            ("env value with a null character", Site("""{"name":"blog","env_production":{"A":"a\u0000"}}""")),
            ("upload metadata with a null character", Upload("""{"a":["\u0000"]}""")),
            ("metadata name with a null character", Change("""{"metadata":{"\u0000":1}}""")),
            ("bearer token", Files(HttpMethod.Get, "photos/files", token, project)),
        ];
        var answers = new List<string>();
        foreach (var (name, request) in sent)
        {
            using var answer = await client.SendAsync(request, Cancel);
            answers.Add($"{name}: {(int)answer.StatusCode} {(await JsonAsync(answer, answer.StatusCode, Cancel)).GetProperty("code").GetString()}");
        }

        Assert.Equal(
            [
                "cursor: 400 pagination.cursor_invalid",
                "body name: 400 request.invalid",
                "body value: 400 request.invalid",
                "env value: 400 request.invalid",
                "env name: 400 request.invalid",
                "upload metadata value: 400 request.validation_failed",
                "upload metadata name: 400 request.validation_failed",
                "metadata value: 400 request.validation_failed",
                "metadata name: 400 request.validation_failed",
                "env value with a null character: 422 site.env_invalid",
                "upload metadata with a null character: 400 request.validation_failed",
                "metadata name with a null character: 400 request.validation_failed",
                "bearer token: 401 auth.token_invalid",
            ], answers);
    }

    [Fact]
    public async Task A_client_registration_answers_invalid_client_metadata()
    {
        var (host, _, _) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();

        foreach (var body in (string[])["""{"redirect_uris":["\ud800"]}""", """{"redirect_uris":["http://localhost/cb"],"client_name":"\ud800"}"""])
        {
            using var answer = await client.PostAsync(new Uri("/oauth/register", UriKind.Relative), Json(body), Cancel);
            Assert.Equal("invalid_client_metadata", (await JsonAsync(answer, HttpStatusCode.BadRequest, Cancel)).GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task An_mcp_message_answers_an_error_the_client_can_read()
    {
        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        var (_, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, scopes: [ApiScopes.DatabaseRead]);

        foreach (var body in (string[])
            [
                """{"jsonrpc":"2.0","id":1,"method":"\ud800"}""",
                """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"\ud800","arguments":{}}}""",
                """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"describe_schema","arguments":{"\ud800":"a"}}}""",
                """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"describe_schema","arguments":{"database":"\ud800"}}}""",
                """{"jsonrpc":"2.0","id":1,"method":"prompts/get","params":{"name":"design_schema","arguments":{"idea":"\ud800"}}}""",
                """{"jsonrpc":"2.0","id":1,"method":"resources/read","params":{"uri":"\ud800"}}""",
                "{",
            ])
        {
            using var answer = await client.SendAsync(McpRaw.Post(agent, body), Cancel);
            var error = (await JsonAsync(answer, HttpStatusCode.BadRequest, Cancel)).GetProperty("error");
            Assert.Equal(-32600, error.GetProperty("code").GetInt32());
        }
    }
}
