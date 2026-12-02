using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the project and platform tests (spec 0012).</summary>
public static class ProjectTestSupport
{
    public const string ProjectHeader = "Orvano-Project";

    /// <summary>A session request that also names a project in <c>Orvano-Project</c>.</summary>
    public static HttpRequestMessage InProject(HttpMethod method, string path, TestSession session, string? project, object? json = null)
    {
        var request = Request(method, path, session, json);
        if (project is not null)
        {
            request.Headers.TryAddWithoutValidation(ProjectHeader, project);
        }

        return request;
    }

    /// <summary>Creates a project through the API and answers its body.</summary>
    public static async Task<JsonElement> CreateProjectAsync(this HttpClient client, TestSession session, string name, CancellationToken cancellationToken) =>
        await JsonAsync(await client.SendAsync(Request(HttpMethod.Post, "/v1/projects", session, new { name }), cancellationToken), HttpStatusCode.Created, cancellationToken);

    /// <summary>Creates a project and answers its ID.</summary>
    public static async Task<string> CreateProjectIdAsync(this HttpClient client, TestSession session, string name, CancellationToken cancellationToken) =>
        (await client.CreateProjectAsync(session, name, cancellationToken)).GetProperty("id").GetString()!;

    /// <summary>Registers a platform on a project and answers its body.</summary>
    public static async Task<JsonElement> CreatePlatformAsync(this HttpClient client, TestSession session, string project, string type, string identifier, CancellationToken cancellationToken, string name = "App") =>
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/platforms", session, project, new { type, name, identifier }), cancellationToken), HttpStatusCode.Created, cancellationToken);

    /// <summary>A host with the pipeline steppable, the instance claimed and the organization made.</summary>
    public static async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(PostgresFixture postgres, CancellationToken cancellationToken, IReadOnlyDictionary<string, string>? more = null, Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? configure = null)
    {
        var owner = await postgres.CreateDatabaseAsync();
        var host = await PipelineTestHost.Create(owner, settings: Settings(more), consumers: false, configure: configure).StartAsync(cancellationToken);
        return (host, owner, await host.ClaimAsAdminAsync(cancellationToken));
    }
}
