using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Modules.Functions.Executor;
using static Orvano.IntegrationTests.AuthTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>One <see cref="GitHubStub"/> per test class (spec 0066).</summary>
public sealed class GitHubStubFixture : IAsyncLifetime
{
    private GitHubStub? _stub;

    public GitHubStub Stub => _stub ?? throw new InvalidOperationException("The stub has not started.");

    public async ValueTask InitializeAsync() => _stub = await GitHubStub.StartAsync();

    public async ValueTask DisposeAsync()
    {
        if (_stub is not null)
        {
            await _stub.DisposeAsync();
        }
    }
}

/// <summary>Helpers for the GitHub App and push deploy tests (spec 0066).</summary>
internal static class GitHubTestSupport
{
    public const string FlowCookie = "__Host-orvano_github_flow";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A host pointed at <paramref name="stub"/> with <paramref name="executor"/> in place of the real client.</summary>
    public static Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartWithGitHubAsync(PostgresFixture postgres, GitHubStub stub,
        FakeExecutor? executor = null, IReadOnlyDictionary<string, string>? more = null)
    {
        var settings = GitHubStub.Settings(stub);
        foreach (var (key, value) in more ?? new Dictionary<string, string>())
        {
            settings[key] = value;
        }

        return ProjectTestSupport.StartAsync(postgres, Cancel, settings,
            services => services.Replace(ServiceDescriptor.Singleton<IExecutorClient>(executor ?? new FakeExecutor())));
    }

    /// <summary>Starts the manifest flow as <paramref name="admin"/>: the answer, the state and the flow cookie's value.</summary>
    public static async Task<(JsonElement Manifest, string State, string Nonce)> StartManifestAsync(HttpClient client, TestSession admin, object? body = null)
    {
        var response = await client.SendAsync(Request(HttpMethod.Post, "/v1/github/app/manifest", admin, body ?? new { owner = "user" }), Cancel);
        var manifest = await JsonAsync(response, HttpStatusCode.OK, Cancel);
        var action = new Uri(manifest.GetProperty("action_url").GetString()!);
        var state = QueryHelpers.ParseQuery(action.Query)["state"].ToString();
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(FlowCookie + "=", StringComparison.Ordinal));
        var nonce = cookie[(FlowCookie.Length + 1)..cookie.IndexOf(';', StringComparison.Ordinal)];
        return (manifest, state, nonce);
    }

    /// <summary>The browser's return from GitHub to the callback, with the flow cookie.</summary>
    public static HttpRequestMessage Callback(string? state, string? code, string? nonce)
    {
        var query = new Dictionary<string, string?>();
        if (state is not null)
        {
            query["state"] = state;
        }

        if (code is not null)
        {
            query["code"] = code;
        }

        var request = new HttpRequestMessage(HttpMethod.Get, QueryHelpers.AddQueryString("/github/app/callback", query));
        if (nonce is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", $"{FlowCookie}={nonce}");
        }

        return request;
    }

    /// <summary>Makes the instance's App through the manifest flow against the stub.</summary>
    public static async Task CreateAppAsync(HttpClient client, TestSession admin, GitHubStub stub)
    {
        var (_, state, nonce) = await StartManifestAsync(client, admin);
        stub.Code = "code" + Guid.NewGuid().ToString("N");
        using var response = await client.SendAsync(Callback(state, stub.Code, nonce), Cancel);
        Assert.Equal(HttpStatusCode.SeeOther, response.StatusCode);
        Assert.EndsWith("/console/settings/?github=created", response.Headers.Location!.ToString(), StringComparison.Ordinal);
    }
}
