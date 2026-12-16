using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the SQL console tests (spec 0039).</summary>
public static class SqlTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A <c>sql_query.run</c> request.</summary>
    public static HttpRequestMessage Sql(TestSession session, string project, string sql, int? maxRows = null, bool dryRun = false)
    {
        object body = maxRows is null ? new { sql } : new { sql, max_rows = maxRows };
        var request = InProject(HttpMethod.Post, "/v1/db/default/sql", session, project, body);
        if (dryRun)
        {
            request.Headers.TryAddWithoutValidation("Orvano-Dry-Run", "true");
        }

        return request;
    }

    /// <summary>Runs a query and answers the <c>200</c> body.</summary>
    public static async Task<JsonElement> RunSqlAsync(this HttpClient client, TestSession session, string project, string sql, int? maxRows = null) =>
        await JsonAsync(await client.SendAsync(Sql(session, project, sql, maxRows), Cancel), HttpStatusCode.OK, Cancel);

    /// <summary>Runs a query and answers the problem, checking its status and code.</summary>
    public static async Task<JsonElement> SqlProblemAsync(this HttpClient client, TestSession session, string project, string sql, HttpStatusCode status, string code) =>
        await ApiTestHost.ProblemAsync(await client.SendAsync(Sql(session, project, sql), Cancel), status, code);

    /// <summary>The rows of a result, each value as text or <see langword="null"/>.</summary>
    public static List<List<string?>> RowsOf(JsonElement result) =>
        [.. result.GetProperty("rows").EnumerateArray().Select(row => row.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.Null ? null : v.GetString()).ToList())];

    /// <summary>A project with a table <c>notes</c> (a text column <c>title</c>) holding the given titles.</summary>
    public static async Task<string> NotesWithRowsAsync(this HttpClient client, TestSession admin, params string[] titles)
    {
        var (project, _) = await client.NotesProjectAsync(admin, PermissionTestSupport.SetRules("notes", read: ["owner"]), $"Notes {Guid.NewGuid():N}"[..14]);
        foreach (var title in titles)
        {
            await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/default/tables/notes/rows", admin, project, new { title }), Cancel), HttpStatusCode.Created, Cancel);
        }

        return project;
    }

    /// <summary>The <c>sql_query.ran</c> audit rows' diffs, oldest first.</summary>
    public static async Task<List<JsonElement>> SqlAuditsAsync(string owner, string project) =>
        [.. (await TenancyTestHelpers.ColumnAsync(owner,
                "SELECT diff::text FROM core.audit_events WHERE action = 'sql_query.ran' AND project_id = $1 ORDER BY occurred_at, id",
                Cancel, ProjectId.Parse(project, null).Value))
            .Select(text => JsonDocument.Parse(text).RootElement.GetProperty("after").Clone())];

    /// <summary>Opens a connection as the project's SQL login, the way the console does.</summary>
    public static async Task<ProjectSqlConnection> OpenSqlLoginAsync(OrvanoAppFactory host, string project) =>
        await host.Services.GetRequiredService<ProjectSqlLogin>().OpenAsync(ProjectId.Parse(project, null), DatabaseId.DefaultOf(ProjectId.Parse(project, null)), TimeSpan.FromSeconds(30), Cancel);

    /// <summary>Runs statements on a connection, one at a time.</summary>
    public static async Task ExecAsync(NpgsqlConnection connection, params string[] statements)
    {
        foreach (var statement in statements)
        {
            await using var command = new NpgsqlCommand(statement, connection);
            await command.ExecuteNonQueryAsync(Cancel);
        }
    }

    /// <summary>The SQLSTATE a statement fails with on the connection, or <see langword="null"/> when it runs.</summary>
    public static async Task<string?> SqlStateOfAsync(NpgsqlConnection connection, string statement)
    {
        try
        {
            await using var command = new NpgsqlCommand(statement, connection);
            await command.ExecuteNonQueryAsync(Cancel);
            return null;
        }
        catch (PostgresException exception)
        {
            return exception.SqlState;
        }
    }
}
