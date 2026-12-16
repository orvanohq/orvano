using System.Net;
using System.Text.Json;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the tables and migrations tests (spec 0028).</summary>
public static class DbTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public static object CreateTable(string table) => new { type = "create_table", table };

    public static object AddColumn(string table, string column, string columnType, bool? required = null, object? @default = null,
        string[]? values = null, string? references = null, string? onDelete = null, bool? unique = null, string? bucket = null) =>
        new Dictionary<string, object?>
        {
            ["type"] = "add_column",
            ["table"] = table,
            ["column"] = column,
            ["column_type"] = columnType,
            ["required"] = required,
            ["default"] = @default,
            ["values"] = values,
            ["references"] = references,
            ["on_delete"] = onDelete,
            ["unique"] = unique,
            ["bucket"] = bucket,
        };

    public static object Op(string type, string table, object? extra = null)
    {
        var body = new Dictionary<string, object?> { ["type"] = type, ["table"] = table };
        if (extra is not null)
        {
            foreach (var property in extra.GetType().GetProperties())
            {
                body[property.Name] = property.GetValue(extra);
            }
        }

        return body;
    }

    public static Task<HttpResponseMessage> PlanAsync(this HttpClient client, TestSession session, string project, object[] operations, string? description = null, bool dryRun = false)
    {
        var request = InProject(HttpMethod.Post, "/v1/db/default/migrations", session, project,
            description is null ? new { operations } : new { description, operations });
        if (dryRun)
        {
            request.Headers.Add("Orvano-Dry-Run", "true");
        }

        return client.SendAsync(request, Cancel);
    }

    public static async Task<JsonElement> PlannedAsync(this HttpClient client, TestSession session, string project, params object[] operations) =>
        await JsonAsync(await client.PlanAsync(session, project, operations), HttpStatusCode.Created, Cancel);

    public static Task<HttpResponseMessage> ApplyAsync(this HttpClient client, TestSession session, string project, string migrationId, string[]? confirm = null, bool dryRun = false)
    {
        var request = InProject(HttpMethod.Post, $"/v1/db/default/migrations/{migrationId}/apply", session, project, confirm is null ? new { } : new { confirm });
        if (dryRun)
        {
            request.Headers.Add("Orvano-Dry-Run", "true");
        }

        return client.SendAsync(request, Cancel);
    }

    /// <summary>Plans and applies, confirming whatever the plan asks for, and answers the applied migration.</summary>
    public static async Task<JsonElement> MigrateAsync(this HttpClient client, TestSession session, string project, params object[] operations)
    {
        var plan = await client.PlannedAsync(session, project, operations);
        var confirm = plan.GetProperty("confirm").EnumerateArray().Select(c => c.GetString()!).ToArray();
        return await JsonAsync(await client.ApplyAsync(session, project, plan.GetProperty("id").GetString()!, confirm), HttpStatusCode.OK, Cancel);
    }

    public static async Task<JsonElement> SchemaAsync(this HttpClient client, TestSession session, string project) =>
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Get, "/v1/db/default/schema", session, project), Cancel), HttpStatusCode.OK, Cancel);

    /// <summary>
    /// Runs SQL in a real tenant transaction of the project: <c>owner</c> is bypass access, <c>api</c> is rules access
    /// (spec 0005), and commits. Answers the first column of every row as text.
    /// </summary>
    public static async Task<List<string?>> AsRoleAsync(OrvanoAppFactory host, string project, string role, string sql, params object?[] parameters)
    {
        var access = role == "owner" ? TenantAccess.Bypass : TenantAccess.Rules;
        await using var transaction = await TenancyTestHelpers.TenantDatabaseOf(host.Services).BeginAsync(ProjectId.Parse(project, null), DatabaseId.DefaultOf(ProjectId.Parse(project, null)), access, null, Cancel);
        var rows = new List<string?>();
        await using (var command = new NpgsqlCommand(sql, transaction.Connection, transaction.Transaction))
        {
            foreach (var parameter in parameters)
            {
                command.Parameters.Add(new NpgsqlParameter { Value = parameter ?? DBNull.Value });
            }

            await using var reader = await command.ExecuteReaderAsync(Cancel);
            while (await reader.ReadAsync(Cancel))
            {
                rows.Add(reader.FieldCount == 0 || reader.IsDBNull(0) ? null : Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        await transaction.CommitAsync(Cancel);
        return rows;
    }

    /// <summary>A table's columns as <c>name type not_null</c>, in order, from the catalog.</summary>
    public const string ColumnsSql = """
        SELECT a.attname || ' ' || format_type(a.atttypid, a.atttypmod) || ' ' || a.attnotnull
        FROM pg_attribute a WHERE a.attrelid = format('%I.%I', $1::text, $2::text)::regclass AND a.attnum > 0 AND NOT a.attisdropped
        ORDER BY a.attnum
        """;

    /// <summary>A list of names, written short (and without CA1861).</summary>
    public static string[] L(params string[] names) => names;
}
