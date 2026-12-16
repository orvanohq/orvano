using System.Net;
using System.Text.Json;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the Rows API tests (spec 0032).</summary>
public static class RowsTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A project with a server key (auth and database scopes), migrated with <paramref name="operations"/>.</summary>
    public static async Task<(string Project, string Key)> RowsProjectAsync(this HttpClient client, TestSession admin, params object[] operations)
    {
        var project = await client.CreateProjectIdAsync(admin, "Rows", Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel,
            [ApiScopes.AuthRead, ApiScopes.AuthWrite, ApiScopes.DatabaseRead, ApiScopes.DatabaseWrite]);
        if (operations.Length > 0)
        {
            await client.MigrateAsync(admin, project, operations);
        }

        return (project, key);
    }

    /// <summary>A Rows API request with a bearer credential (a user token or a key), or none for a guest.</summary>
    public static HttpRequestMessage Rows(HttpMethod method, string path, string? bearer, string project, object? json = null) =>
        bearer is null ? Anonymous(method, "/v1/db/default/" + path, project, json) : WithUser(method, "/v1/db/default/" + path, bearer, project, json);

    /// <summary>A request with a raw JSON body.</summary>
    public static HttpRequestMessage RawRows(HttpMethod method, string path, string? bearer, string project, string body)
    {
        var request = Rows(method, path, bearer, project);
        request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        return request;
    }

    /// <summary>Sends and reads the JSON answer, checking the status.</summary>
    public static async Task<JsonElement> RowsJsonAsync(this HttpClient client, HttpRequestMessage request, HttpStatusCode status = HttpStatusCode.OK) =>
        await JsonAsync(await client.SendAsync(request, Cancel), status, Cancel);

    /// <summary>Creates a row and answers it.</summary>
    public static Task<JsonElement> InsertAsync(this HttpClient client, string? bearer, string project, string table, object row) =>
        client.RowsJsonAsync(Rows(HttpMethod.Post, table, bearer, project, row), HttpStatusCode.Created);

    /// <summary>The <c>data</c> of a list.</summary>
    public static async Task<List<JsonElement>> ListAsync(this HttpClient client, string? bearer, string project, string pathAndQuery) =>
        [.. (await client.RowsJsonAsync(Rows(HttpMethod.Get, pathAndQuery, bearer, project))).GetProperty("data").EnumerateArray()];

    /// <summary>The outbox events of a project as <c>type actor_type resource</c>, in order.</summary>
    public static Task<List<string>> OutboxAsync(string owner, string project) =>
        ColumnAsync(owner, "SELECT type || ' ' || actor_type || ' ' || coalesce(resource, '-') FROM core.outbox_events WHERE project_id = $1 AND type LIKE 'db.row.%' ORDER BY seq",
            Cancel, Orvano.Wire.Ids.ProjectId.Parse(project, null).Value);

    /// <summary>The audit rows of a project's row changes as <c>action actor_type target_id</c>, in time order.</summary>
    public static Task<List<string>> AuditAsync(string owner, string project) =>
        ColumnAsync(owner, "SELECT action || ' ' || actor_type || ' ' || target_type FROM core.audit_events WHERE project_id = $1 AND action LIKE 'db.row.%' ORDER BY occurred_at, id",
            Cancel, Orvano.Wire.Ids.ProjectId.Parse(project, null).Value);

    /// <summary>The payloads of a project's row events, in order.</summary>
    public static async Task<List<JsonElement>> PayloadsAsync(string owner, string project, string type) =>
        [.. (await ColumnAsync(owner, "SELECT payload::text FROM core.outbox_events WHERE project_id = $1 AND type = $2 ORDER BY seq",
            Cancel, Orvano.Wire.Ids.ProjectId.Parse(project, null).Value, type)).Select(text => JsonDocument.Parse(text).RootElement.Clone())];

    /// <summary>A <c>create_table</c> then columns, as migration operations.</summary>
    public static object[] Table(string table, params (string Name, string Type)[] columns) =>
        [CreateTable(table), .. columns.Select(c => AddColumn(table, c.Name, c.Type))];

    /// <summary>A problem's <c>errors</c> as <c>in field code</c>.</summary>
    public static List<string> Errors(JsonElement problem) =>
        [.. problem.GetProperty("errors").EnumerateArray().Select(e => $"{e.GetProperty("in").GetString()} {e.GetProperty("field").GetString()} {e.GetProperty("code").GetString()}")];

    /// <summary>Sends and checks a problem.</summary>
    public static async Task<JsonElement> RowsProblemAsync(this HttpClient client, HttpRequestMessage request, HttpStatusCode status, string code) =>
        await ApiTestHost.ProblemAsync(await client.SendAsync(request, Cancel), status, code);
}
