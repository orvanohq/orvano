using System.Net;
using System.Text;
using System.Text.Json;
using Orvano.Wire.Sandbox;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the call tests (spec 0062).</summary>
internal static class CallTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Creates <paramref name="name"/> with <paramref name="invoke"/>, builds and deploys it, and answers its ID.</summary>
    public static async Task<string> DeployedAsync(this HttpClient client, OrvanoAppFactory host, TestSession admin, string project, string[] invoke,
        string name = "hello", object? more = null)
    {
        var function = await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, "", admin, project, new { name, runtime = "node22", invoke }), Cancel),
            HttpStatusCode.Created, Cancel);
        await JsonAsync(await client.SendAsync(Fn(HttpMethod.Post, $"/{name}/builds?deploy=true", admin, project, content: SourceForm(NodeSource())), Cancel),
            HttpStatusCode.Created, Cancel);
        await host.RunBuildsAsync();
        _ = more;
        return function.GetProperty("id").GetString()!;
    }

    /// <summary>
    /// An executor answer that echoes the request it was sent: status 200, the request's headers as a JSON body, a
    /// <c>Set-Cookie</c> and a <c>Content-Security-Policy</c> that must be dropped, an <c>x-echo</c> holding the key, and
    /// log lines that print the key.
    /// </summary>
    public static Func<SandboxInvocationRequest, Task<SandboxInvocationResult>> Echo(int status = 200) => request =>
    {
        var headers = request.Request.Headers ?? new Dictionary<string, string>();
        var key = headers.TryGetValue("Orvano-Key", out var k) ? k : "";
        var body = JsonSerializer.Serialize(new
        {
            method = request.Request.Method,
            path = request.Request.Path,
            query = request.Request.Query,
            headers,
            body = request.Request.BodyBase64 is null ? null : Encoding.UTF8.GetString(Convert.FromBase64String(request.Request.BodyBase64)),
        });
        var now = DateTimeOffset.UtcNow;
        return Task.FromResult(new SandboxInvocationResult(SandboxOutcome.Ok, status,
            new Dictionary<string, string>
            {
                ["Content-Type"] = "application/json",
                ["Set-Cookie"] = "session=stolen",
                ["Content-Security-Policy"] = "script-src *",
                ["X-Echo"] = key,
                ["Orvano-Thing"] = "dropped",
            },
            Convert.ToBase64String(Encoding.UTF8.GetBytes(body)), 21, true, "sbx_fake",
            [
                new SandboxLogLine(now, "stdout", "plain line with key " + key),
                new SandboxLogLine(now, "stderr", """{"level":"warn","message":"structured","user":"u1"}"""),
            ],
            0, true));
    };

    /// <summary>The headers the executor was sent for the last call.</summary>
    public static IReadOnlyDictionary<string, string> LastHeaders(this FakeExecutor executor) => executor.Invocations.Last().Request.Headers!;

    /// <summary>A <c>/fn</c> request with an optional bearer.</summary>
    public static HttpRequestMessage Call(HttpMethod method, string project, string path, string? bearer = null, string? body = null)
    {
        var request = new HttpRequestMessage(method, $"/fn/{project}/{path}");
        if (bearer is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "text/plain");
        }

        return request;
    }

    /// <summary>The run rows of a project, newest first, as <c>outcome trigger caller_type depth</c>.</summary>
    public static Task<List<string>> RunsAsync(string owner, string project) =>
        TenancyTestHelpers.ColumnAsync(owner,
            "SELECT outcome || ' ' || trigger || ' ' || caller_type || ' ' || depth FROM functions.runs WHERE project_id = $1 ORDER BY started_at DESC, id DESC",
            Cancel, Orvano.Wire.Ids.ProjectId.Parse(project, null).Value);
}
