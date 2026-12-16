using System.Net;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.RowsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0032: the management twins, the access marks, dry runs, idempotency and the closed table check (AC-19 to AC-21, AC-25).</summary>
public sealed class RowsAccessTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static HttpRequestMessage Twin(HttpMethod method, string path, TestSession session, string project, object? json = null) =>
        InProject(method, "/v1/db/default/tables/" + path, session, project, json);

    [Fact]
    public async Task Members_reach_rows_through_the_twins_by_role_and_bypass_rules()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["owner"], create: ["users"], update: ["owner"], delete: ["owner"]));
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel, "dev@orvano.example.com");
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var mine = (await client.InsertAsync(user.AccessToken, project, "notes", new { title = "user's" })).GetProperty("id").GetString()!;

        var response = await client.SendAsync(Twin(HttpMethod.Post, "notes/rows", developer, project, new { title = "dev", owner_id = user.UserId }), Cancel);
        var created = await JsonAsync(response, HttpStatusCode.Created, Cancel);
        var id = created.GetProperty("id").GetString()!;
        Assert.Equal($"/v1/db/default/tables/notes/rows/{id}", response.Headers.Location?.OriginalString);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());

        Assert.Equal(2, (await JsonAsync(await client.SendAsync(Twin(HttpMethod.Get, "notes/rows", viewer, project), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("data").GetArrayLength());
        Assert.Equal(2, (await JsonAsync(await client.SendAsync(Twin(HttpMethod.Get, "notes/rows/count", viewer, project), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("count").GetInt64());
        Assert.Equal("user's", (await JsonAsync(await client.SendAsync(Twin(HttpMethod.Get, $"notes/rows/{mine}", viewer, project), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("title").GetString());
        await ApiTestHost.ProblemAsync(await client.SendAsync(Twin(HttpMethod.Patch, $"notes/rows/{mine}", viewer, project, new { title = "v" }), Cancel), HttpStatusCode.Forbidden, "auth.role_required");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Twin(HttpMethod.Post, "notes/rows/bulk", viewer, project, new { rows = new[] { new { title = "v" } } }), Cancel), HttpStatusCode.Forbidden, "auth.role_required");

        Assert.Equal("dev!", (await JsonAsync(await client.SendAsync(Twin(HttpMethod.Patch, $"notes/rows/{mine}", developer, project, new { title = "dev!" }), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("title").GetString());
        var noCsrf = Request(HttpMethod.Delete, $"/v1/db/default/tables/notes/rows/{mine}", developer, csrf: false);
        noCsrf.Headers.TryAddWithoutValidation(ProjectHeader, project);
        await ApiTestHost.ProblemAsync(await client.SendAsync(noCsrf, Cancel), HttpStatusCode.Forbidden, "auth.csrf_failed");
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Twin(HttpMethod.Delete, $"notes/rows/{mine}", developer, project), Cancel)).StatusCode);
        Assert.Equal(["dev"], (await client.ListAsync(user.AccessToken, project, "notes")).Select(r => r.GetProperty("title").GetString()));

        // Each caller kind stays on its own surface.
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Get, "/v1/db/default/tables/notes/rows", key, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Rows(HttpMethod.Get, "tables/notes/rows", user.AccessToken, project), Cancel), HttpStatusCode.Forbidden, "auth.forbidden");
        // A guest endpoint never reads the console cookie (spec 0030), so a member there is a guest, and notes is closed to guests.
        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/default/notes", viewer, project), Cancel), HttpStatusCode.NotFound, "db.table_not_found");
    }

    [Fact]
    public async Task Client_endpoints_check_tokens_and_scopes()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["users"]));
        var (_, readOnly) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.DatabaseRead], "Reader");

        Assert.Empty(await client.ListAsync(readOnly, project, "notes"));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Rows(HttpMethod.Post, "notes", readOnly, project, new { title = "x" }), Cancel), HttpStatusCode.Forbidden, "auth.scope_required");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Rows(HttpMethod.Get, "notes", "eyJhbGciOiJFUzI1NiJ9.e30.c2ln", project), Cancel)).StatusCode);
    }

    [Fact]
    public async Task A_dry_run_rolls_back_and_an_idempotent_retry_replays()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, SetRules("notes", read: ["any"], create: ["users"]));
        var (_, developer) = await host.JoinAsync(admin, "developer", Cancel);

        foreach (var request in new[] { Rows(HttpMethod.Post, "notes", key, project, new { title = "dry" }), Twin(HttpMethod.Post, "notes/rows", developer, project, new { title = "dry" }) })
        {
            request.Headers.Add("Orvano-Dry-Run", "true");
            var envelope = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);
            Assert.Equal("dry", envelope.GetProperty("result").GetProperty("title").GetString());
            Assert.Equal("db.row.created", Assert.Single(envelope.GetProperty("effects").GetProperty("events").EnumerateArray()).GetProperty("type").GetString());
        }

        Assert.Empty(await client.ListAsync(key, project, "notes"));
        Assert.Empty(await OutboxAsync(owner, project));

        HttpRequestMessage Create()
        {
            var request = Rows(HttpMethod.Post, "notes", key, project, new { title = "once" });
            request.Headers.Add("Idempotency-Key", "row-once");
            return request;
        }

        var first = await JsonAsync(await client.SendAsync(Create(), Cancel), HttpStatusCode.Created, Cancel);
        var again = await client.SendAsync(Create(), Cancel);
        Assert.Equal(first.GetRawText(), (await JsonAsync(again, HttpStatusCode.Created, Cancel)).GetRawText());
        Assert.True(again.Headers.Contains("Idempotency-Replayed"));
        Assert.Single(await client.ListAsync(key, project, "notes"));
    }

    [Fact]
    public async Task A_closed_table_is_missing_before_the_query_and_an_impossible_write_is_denied_before_the_body()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.RowsProjectAsync(admin,
            CreateTable("secrets"), AddColumn("secrets", "value", "text"),
            CreateTable("board"), AddColumn("board", "text", "text"), SetRules("board", read: ["any"]));
        var user = await client.SignedInUserAsync(key, project, Cancel);

        foreach (var bearer in new[] { null, user.AccessToken })
        {
            await client.RowsProblemAsync(Rows(HttpMethod.Get, "secrets?filter=nope.eq.1&bogus=1", bearer, project), HttpStatusCode.NotFound, "db.table_not_found");
            await client.RowsProblemAsync(Rows(HttpMethod.Get, "secrets/count", bearer, project), HttpStatusCode.NotFound, "db.table_not_found");
            await client.RowsProblemAsync(Rows(HttpMethod.Post, "secrets", bearer, project, new { nope = 1 }), HttpStatusCode.NotFound, "db.table_not_found");
            await client.RowsProblemAsync(Rows(HttpMethod.Delete, "secrets/0190a2b3-c4d5-7e6f-8a9b-0c1d2e3f4a5b", bearer, project), HttpStatusCode.NotFound, "db.table_not_found");
            await client.RowsProblemAsync(Rows(HttpMethod.Post, "board", bearer, project, new { nope = 1 }), HttpStatusCode.Forbidden, "db.permission_denied");
            await client.RowsProblemAsync(Rows(HttpMethod.Post, "board/bulk", bearer, project, new { rows = 5 }), HttpStatusCode.Forbidden, "db.permission_denied");
        }

        await client.RowsProblemAsync(Rows(HttpMethod.Get, "tables", key, project), HttpStatusCode.NotFound, "db.table_not_found");
        await client.RowsProblemAsync(Rows(HttpMethod.Get, "Secrets", key, project), HttpStatusCode.NotFound, "db.table_not_found");
        Assert.Empty(await client.ListAsync(key, project, "secrets"));
    }

    [Fact]
    public async Task Each_twin_differs_from_its_client_endpoint_only_by_path_surface_name_and_access_mark()
    {
        await using var host = new OrvanoAppFactory(ApiTestHost.UnreachableDatabase);
        var endpoints = host.Services.GetRequiredService<IEnumerable<EndpointDataSource>>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName is { } name && (name.StartsWith("row.", StringComparison.Ordinal) || name.StartsWith("table_row.", StringComparison.Ordinal)))
            .ToDictionary(e => e.Metadata.GetMetadata<IEndpointNameMetadata>()!.EndpointName);
        Assert.Equal(14, endpoints.Count);

        foreach (var (name, row) in endpoints.Where(e => e.Key.StartsWith("row.", StringComparison.Ordinal)))
        {
            var twin = endpoints["table_" + name];
            Assert.Equal(row.RoutePattern.RawText!.Replace("db/{database}/{table}", "db/{database}/tables/{table}/rows", StringComparison.Ordinal), twin.RoutePattern.RawText);
            Assert.Equal(row.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods, twin.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods);
            Assert.Equal(row.Metadata.GetMetadata<Microsoft.AspNetCore.Http.Metadata.IEndpointSummaryMetadata>()!.Summary, twin.Metadata.GetMetadata<Microsoft.AspNetCore.Http.Metadata.IEndpointSummaryMetadata>()!.Summary);
            Assert.Equal(row.Metadata.GetMetadata<System.Reflection.MethodInfo>(), twin.Metadata.GetMetadata<System.Reflection.MethodInfo>());
            Assert.Equal(row.Metadata.GetOrderedMetadata<DeclaredErrorsMetadata>()[0].Errors, twin.Metadata.GetOrderedMetadata<DeclaredErrorsMetadata>()[0].Errors.Where(e => e != AccessErrors.CsrfFailed));
            Assert.Equal(ApiSurface.Client, row.Metadata.GetMetadata<SurfaceMetadata>()!.Surface);
            Assert.Equal(ApiSurface.Management, twin.Metadata.GetMetadata<SurfaceMetadata>()!.Surface);
            Assert.NotNull(row.Metadata.GetMetadata<AllowsGuestsMetadata>());
            Assert.NotNull(row.Metadata.GetMetadata<RequiresScopeMetadata>());
            Assert.Null(row.Metadata.GetMetadata<RequiresRoleMetadata>());
            Assert.Null(twin.Metadata.GetMetadata<AllowsGuestsMetadata>());
            Assert.Null(twin.Metadata.GetMetadata<RequiresScopeMetadata>());
            Assert.NotNull(twin.Metadata.GetMetadata<RequiresRoleMetadata>());
        }
    }
}
