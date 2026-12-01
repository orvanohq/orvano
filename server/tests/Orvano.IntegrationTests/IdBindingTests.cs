using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;

namespace Orvano.IntegrationTests;

/// <summary>
/// A route or query parameter typed as an ID answers <c>id.wrong_type</c> or <c>id.invalid</c>, and any other binding
/// failure answers its own 4xx, never 500 (spec 0005, AC-3). Feature 7 has no public endpoint, so the tests map test
/// only endpoints into the /v1 group with AddV1Endpoints. Postgres is never contacted.
/// </summary>
public sealed class IdBindingTests : IAsyncDisposable
{
    private const string UnreachableDatabase = "Host=127.0.0.1;Port=1;Database=orvano;Username=orvano;Password=unused";

    private readonly OrvanoAppFactory _factory = new(UnreachableDatabase, configureServices: services =>
        services.AddV1Endpoints(TestEndpoints.Map));

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_valid_id_binds()
    {
        var project = ProjectId.New();
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync($"/v1/test/projects/{project}", Cancel);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(project.ToString(), await response.Content.ReadAsStringAsync(Cancel));
    }

    [Theory]
    [InlineData("/v1/test/projects/{0}", "project_id")]
    [InlineData("/v1/test/search?project_id={0}", "project_id")]
    public async Task An_id_of_another_kind_answers_id_wrong_type_naming_both_kinds(string template, string parameter)
    {
        var key = ApiKeyId.New().ToString();

        var body = await GetProblemAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, template, key), HttpStatusCode.BadRequest);

        Assert.Equal("https://orvano.dev/errors/id.wrong_type", body.GetProperty("type").GetString());
        Assert.Equal("Wrong kind of ID", body.GetProperty("title").GetString());
        Assert.Equal("id.wrong_type", body.GetProperty("code").GetString());
        Assert.Equal($"Expected a project ID (prj_...) in '{parameter}', got an API key ID (key_...).", body.GetProperty("detail").GetString());
        Assert.Equal("Send the ID that starts with prj_.", body.GetProperty("hint").GetString());
        Assert.DoesNotContain(key[4..], body.GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("PRJ_01h455vb4pex5vsknk084sn02q")]
    [InlineData("prj_short")]
    [InlineData("hello")]
    public async Task A_value_that_is_not_an_id_answers_id_invalid(string value)
    {
        var body = await GetProblemAsync($"/v1/test/projects/{value}", HttpStatusCode.BadRequest);

        Assert.Equal("id.invalid", body.GetProperty("code").GetString());
        Assert.Equal("Invalid ID", body.GetProperty("title").GetString());
        Assert.Equal("The value in 'project_id' is not a valid project ID.", body.GetProperty("detail").GetString());
        Assert.Equal("A project ID is prj_ followed by 26 lowercase letters and digits.", body.GetProperty("hint").GetString());
        Assert.DoesNotContain(value, body.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_secret_answers_id_invalid_and_is_never_repeated()
    {
        const string Secret = "ork_live_s3cr3tvalue0123456789";

        var body = await GetProblemAsync($"/v1/test/projects/{Secret}", HttpStatusCode.BadRequest);

        Assert.Equal("id.invalid", body.GetProperty("code").GetString());
        Assert.Equal("This looks like a secret, not an ID. Never send a key or token where an ID belongs.", body.GetProperty("hint").GetString());
        Assert.DoesNotContain("s3cr3t", body.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("s3cr3t", _factory.Logs.AllText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/v1/test/count?count=many")]
    [InlineData("/v1/test/count")]
    public async Task Any_other_binding_failure_answers_request_invalid_not_500(string path)
    {
        var body = await GetProblemAsync(path, HttpStatusCode.BadRequest);

        Assert.Equal("request.invalid", body.GetProperty("code").GetString());
        Assert.Equal(400, body.GetProperty("status").GetInt32());
    }

    public ValueTask DisposeAsync() => _factory.DisposeAsync();

    private async Task<JsonElement> GetProblemAsync(string path, HttpStatusCode status)
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync(path, Cancel);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        return json.RootElement.Clone();
    }

    // Mapped into the /v1 group, so the whole shared pipeline (spec 0006) sits in front of them.
    private static class TestEndpoints
    {
        public static void Map(RouteGroupBuilder v1)
        {
            v1.MapGet("/test/projects/{project_id}", ([FromRoute(Name = "project_id")] ProjectId projectId) => projectId.ToString()).WithSurface(ApiSurface.Management).AllowAnonymous().ExcludeFromDescription();
            v1.MapGet("/test/search", ([FromQuery(Name = "project_id")] ProjectId projectId) => projectId.ToString()).WithSurface(ApiSurface.Management).AllowAnonymous().ExcludeFromDescription();
            v1.MapGet("/test/count", (int count) => count).WithSurface(ApiSurface.Management).AllowAnonymous().ExcludeFromDescription();
        }
    }
}
