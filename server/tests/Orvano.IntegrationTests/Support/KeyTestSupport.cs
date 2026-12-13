using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Core;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the API key tests (spec 0013).</summary>
public static class KeyTestSupport
{
    /// <summary>The form every secret has (AC-1).</summary>
    public const string SecretPattern = "^ork_[0-9a-hjkmnp-tv-z]{48}$";

    /// <summary>Creates a key through the API as <paramref name="session"/>, and answers its body and secret.</summary>
    public static async Task<(JsonElement Body, string Secret)> CreateKeyAsync(this HttpClient client, TestSession session, string project, CancellationToken cancellationToken,
        string[]? scopes = null, string name = "Backend", DateTimeOffset? expiresAt = null)
    {
        var body = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/api_keys", session, project,
            new { name, scopes = scopes ?? [ApiScopes.DatabaseRead], expires_at = expiresAt }), cancellationToken), HttpStatusCode.Created, cancellationToken);
        return (body, body.GetProperty("secret").GetString()!);
    }

    /// <summary>A request signed with a key, and nothing else.</summary>
    public static HttpRequestMessage WithKey(HttpMethod method, string path, string? secret, string? project = null, object? json = null, string scheme = "Bearer", string? peer = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (secret is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", $"{scheme} {secret}");
        }

        if (project is not null)
        {
            request.Headers.TryAddWithoutValidation(ProjectHeader, project);
        }

        if (peer is not null)
        {
            request.Headers.Add(ApiTestHost.PeerHeader, peer);
        }

        if (json is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(json), System.Text.Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        }

        return request;
    }

    /// <summary>A host with the key probes and a manual clock.</summary>
    public static Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartWithProbesAsync(PostgresFixture postgres, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? more = null, TimeProvider? clock = null) =>
        StartAsync(postgres, cancellationToken, more, services =>
        {
            KeyProbes.Register(services);
            if (clock is not null)
            {
                services.Replace(ServiceDescriptor.Singleton(clock));
            }
        });
}

/// <summary>
/// Probes a key may call (spec 0013, "Critical test scenarios"): a <c>server</c> read with a scope and the project mark,
/// a <c>server</c> write that writes an event, a <c>client</c> read with no project, and a <c>/v1</c> route with no
/// surface tag. Hidden from the contract.
/// </summary>
public static class KeyProbes
{
    public static void Register(IServiceCollection services) => services.AddV1Endpoints(Map);

    private static void Map(RouteGroupBuilder v1)
    {
        var keys = v1.MapGroup("/test/keys").ExcludeFromDescription();
        keys.MapGet("/read", Whoami).WithSurface(ApiSurface.Server).RequiresScope(ApiScopes.DatabaseRead).RequiresProject();
        keys.MapGet("/any", Whoami).WithSurface(ApiSurface.Server).RequiresNoScope().RequiresProject();
        keys.MapPost("/write", WriteAsync).WithSurface(ApiSurface.Server).RequiresScope(ApiScopes.DatabaseWrite).RequiresProject();
        keys.MapGet("/client", Whoami).WithSurface(ApiSurface.Client).RequiresScope(ApiScopes.StorageRead);
        keys.MapGet("/unscoped", Whoami).WithSurface(ApiSurface.Server);
        keys.MapGet("/untagged", Whoami);
        keys.MapGet("/open", () => Results.Ok(new { ok = true })).WithSurface(ApiSurface.Server).AllowAnonymous();

        // Spec 0065, AC-3: an exception whose text holds what a log must never show.
        keys.MapPost("/throw", ThrowPlanted).WithSurface(ApiSurface.Server).RequiresNoScope().RequiresProject();
    }

    /// <summary>The planted text <see cref="ThrowPlanted"/> throws.</summary>
    public const string PlantedDetail = "PLANTED_DETAIL select * from logs.entries where secret = 'hunter2'";

    private static IResult ThrowPlanted() => throw new InvalidOperationException(PlantedDetail);

    private static IResult Whoami(ITenantContext tenant) =>
        Results.Ok(new
        {
            actor_type = tenant.Actor.Type.ToString(),
            actor_id = tenant.Actor.Id,
            actor_name = tenant.Actor.Name,
            organization_id = tenant.OrganizationId?.ToString(),
            project_id = tenant.ProjectId?.ToString(),
        });

    private static async Task<IResult> WriteAsync(ITenantContext tenant, NpgsqlDataSource database, IOutboxWriter outbox, TimeProvider time, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await outbox.WriteAsync(connection, transaction, PipelineProbes.Noted, tenant.OrganizationId, tenant.ProjectId, null, new ProbeNote("by key"), time.GetUtcNow(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(new { ok = true });
    }
}
