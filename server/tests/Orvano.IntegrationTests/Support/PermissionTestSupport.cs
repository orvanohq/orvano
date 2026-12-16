using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Permissions;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the permission engine tests (spec 0030).</summary>
public static class PermissionTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A host with the key, user and row probes.</summary>
    public static Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartWithRowsAsync(PostgresFixture postgres, CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? more = null, TimeProvider? clock = null) =>
        StartAsync(postgres, cancellationToken, more, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            RowProbes.Register(services);
            if (clock is not null)
            {
                services.Replace(ServiceDescriptor.Singleton(clock));
            }
        });

    /// <summary>A <c>set_rules</c> operation; a null action is left out (kept).</summary>
    public static object SetRules(string table, string[]? read = null, string[]? create = null, string[]? update = null, string[]? delete = null)
    {
        var rules = new Dictionary<string, object?>();
        if (read is not null)
        {
            rules["read"] = read;
        }

        if (create is not null)
        {
            rules["create"] = create;
        }

        if (update is not null)
        {
            rules["update"] = update;
        }

        if (delete is not null)
        {
            rules["delete"] = delete;
        }

        return new Dictionary<string, object?> { ["type"] = "set_rules", ["table"] = table, ["rules"] = rules };
    }

    /// <summary>
    /// A project with a server key (auth and database scopes), a table <c>notes</c> with a text column <c>title</c>,
    /// and its rules set as given.
    /// </summary>
    public static async Task<(string Project, string Key)> NotesProjectAsync(this HttpClient client, TestSession admin, object rules, string name = "Notes")
    {
        var project = await client.CreateProjectIdAsync(admin, name, Cancel);
        var (_, key) = await client.CreateKeyAsync(admin, project, Cancel,
            [ApiScopes.AuthRead, ApiScopes.AuthWrite, ApiScopes.DatabaseRead, ApiScopes.DatabaseWrite]);
        await client.MigrateAsync(admin, project, CreateTable("notes"), AddColumn("notes", "title", "text"), rules);
        return (project, key);
    }

    /// <summary>The row probe requests, with a bearer credential (a user token or a key) or none.</summary>
    public static HttpRequestMessage ListRows(string? bearer, string project, string table = "notes") =>
        WithKey(HttpMethod.Get, $"/v1/test/rows/{table}", bearer, project);

    public static HttpRequestMessage GetRow(string? bearer, string project, string id, string table = "notes") =>
        WithKey(HttpMethod.Get, $"/v1/test/rows/{table}/{id}", bearer, project);

    public static HttpRequestMessage CreateRow(string? bearer, string project, string title, string? ownerId = null, string table = "notes") =>
        WithKey(HttpMethod.Post, $"/v1/test/rows/{table}", bearer, project, ownerId is null ? new { title } : new { title, owner_id = ownerId });

    public static HttpRequestMessage UpdateRow(string? bearer, string project, string id, object body, string table = "notes") =>
        WithKey(HttpMethod.Patch, $"/v1/test/rows/{table}/{id}", bearer, project, body);

    public static HttpRequestMessage DeleteRow(string? bearer, string project, string id, string table = "notes") =>
        WithKey(HttpMethod.Delete, $"/v1/test/rows/{table}/{id}", bearer, project);

    /// <summary>The titles a caller lists, sorted.</summary>
    public static async Task<List<string>> TitlesAsync(this HttpClient client, string? bearer, string project, string table = "notes")
    {
        var body = await JsonAsync(await client.SendAsync(ListRows(bearer, project, table), Cancel), HttpStatusCode.OK, Cancel);
        return [.. body.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("title").GetString()!).Order(StringComparer.Ordinal)];
    }

    /// <summary>Creates a row and answers its ID.</summary>
    public static async Task<string> CreatedRowAsync(this HttpClient client, string? bearer, string project, string title, string? ownerId = null, string table = "notes") =>
        (await JsonAsync(await client.SendAsync(CreateRow(bearer, project, title, ownerId, table), Cancel), HttpStatusCode.OK, Cancel)).GetProperty("id").GetString()!;

    /// <summary>The <c>count</c> of an update or delete probe.</summary>
    public static async Task<int> CountAsync(this HttpClient client, HttpRequestMessage request) =>
        (await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel)).GetProperty("count").GetInt32();

    /// <summary>The UUID inside a <c>usr_</c> ID, the value <c>owner_id</c> holds.</summary>
    public static string Uuid(string userId) => Orvano.Wire.Ids.UserId.Parse(userId, null).Value.ToString();
}

/// <summary>
/// The row probes of spec 0030 ("API surface"): <c>client</c> endpoints under <c>/v1/test/rows/{table}</c>, each running
/// one fixed parameterized statement through <see cref="ICallerDatabase"/>. A policy refusal (<c>42501</c>) answers
/// <c>403</c> <c>test.rls_refused</c>. Hidden from the contract.
/// </summary>
public static partial class RowProbes
{
    public static readonly ErrorDefinition RlsRefused = new("test.rls_refused", 403, "Refused by a rule", "A row level security policy refused the statement.", "None.");

    public static void Register(IServiceCollection services)
    {
        services.AddErrors(RlsRefused);
        services.AddV1Endpoints(Map);
    }

    private static void Map(RouteGroupBuilder v1)
    {
        var rows = v1.MapGroup("/test/rows/{table}").ExcludeFromDescription().WithSurface(ApiSurface.Client).AllowsGuests().RequiresProject();
        rows.MapGet("", ListAsync).RequiresScope(ApiScopes.DatabaseRead);
        rows.MapGet("/{id}", GetAsync).RequiresScope(ApiScopes.DatabaseRead);
        rows.MapPost("", CreateAsync).RequiresScope(ApiScopes.DatabaseWrite);
        rows.MapPatch("/{id}", UpdateAsync).RequiresScope(ApiScopes.DatabaseWrite);
        rows.MapDelete("/{id}", DeleteAsync).RequiresScope(ApiScopes.DatabaseWrite);

        // Project members reach rows only through management endpoints, gated by their role mark (spec 0030, AC-7).
        var members = v1.MapGroup("/test/member_rows/{table}").ExcludeFromDescription().WithSurface(ApiSurface.Management).RequiresProject();
        members.MapGet("", ListAsync).RequiresRole(ApiRole.Viewer);
        members.MapPatch("/{id}", UpdateAsync).RequiresRole(ApiRole.Developer);

        // The caller the engine resolved, for the matrix tests.
        rows.MapGet("/caller", (ICallerDatabase database) => Results.Ok(new
        {
            kind = database.Caller.KindName,
            user_id = database.Caller.UserId?.ToString(),
            labels = database.Caller.Labels,
            bypass = database.Caller.Bypass,
        })).RequiresScope(ApiScopes.DatabaseRead);
    }

    private static Task<IResult> ListAsync(string table, ICallerDatabase database, CancellationToken cancellationToken) =>
        RunAsync(database, table, $"SELECT id, owner_id, title FROM {Name(table)} ORDER BY created_at, id", [], read: true, cancellationToken);

    private static Task<IResult> GetAsync(string table, Guid id, ICallerDatabase database, CancellationToken cancellationToken) =>
        RunAsync(database, table, $"SELECT id, owner_id, title FROM {Name(table)} WHERE id = $1", [Uuid(id)], read: true, cancellationToken);

    private static Task<IResult> CreateAsync(string table, JsonElement body, ICallerDatabase database, CancellationToken cancellationToken)
    {
        // No RETURNING: under rules it needs read on the new row too (spec 0030, "Security model").
        var id = Guid.CreateVersion7();
        return RunAsync(database, table, $"INSERT INTO {Name(table)} (id, owner_id, title) VALUES ($1, $2, $3)",
            [Uuid(id), Uuid(OwnerOf(body)), Text(TitleOf(body))], read: false, cancellationToken, id);
    }

    private static Task<IResult> UpdateAsync(string table, Guid id, JsonElement body, ICallerDatabase database, CancellationToken cancellationToken) =>
        body.TryGetProperty("owner_id", out _)
            ? RunAsync(database, table, $"UPDATE {Name(table)} SET owner_id = $2, title = coalesce($3, title) WHERE id = $1",
                [Uuid(id), Uuid(OwnerOf(body)), Text(TitleOf(body))], read: false, cancellationToken)
            : RunAsync(database, table, $"UPDATE {Name(table)} SET title = $2 WHERE id = $1", [Uuid(id), Text(TitleOf(body))], read: false, cancellationToken);

    private static Task<IResult> DeleteAsync(string table, Guid id, ICallerDatabase database, CancellationToken cancellationToken) =>
        RunAsync(database, table, $"DELETE FROM {Name(table)} WHERE id = $1", [Uuid(id)], read: false, cancellationToken);

    private static async Task<IResult> RunAsync(ICallerDatabase database, string table, string sql, NpgsqlParameter[] parameters, bool read, CancellationToken cancellationToken, Guid? created = null)
    {
        await using var transaction = await database.BeginAsync(DatabaseId.DefaultOf(database.Project), cancellationToken);
        try
        {
            await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction.Transaction);
            command.Parameters.AddRange(parameters);
            if (!read)
            {
                var count = await command.ExecuteNonQueryAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return created is { } id ? Results.Ok(new { id = id.ToString(), count }) : Results.Ok(new { count });
            }

            var rows = new List<object>();
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    rows.Add(new
                    {
                        id = reader.GetGuid(0).ToString(),
                        owner_id = reader.IsDBNull(1) ? null : reader.GetGuid(1).ToString(),
                        title = reader.IsDBNull(2) ? null : reader.GetString(2),
                    });
                }
            }

            await transaction.CommitAsync(cancellationToken);
            return Results.Ok(new { table, rows });
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            return RlsRefused.Problem(exception.MessageText);
        }
    }

    private static string Name(string table) => TableName().IsMatch(table) ? $"\"{table}\"" : throw new ArgumentException("Not a table name.", nameof(table));

    private static Guid? OwnerOf(JsonElement body) =>
        body.TryGetProperty("owner_id", out var owner) && owner.ValueKind == JsonValueKind.String ? Guid.Parse(owner.GetString()!) : null;

    private static string? TitleOf(JsonElement body) =>
        body.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String ? title.GetString() : null;

    private static NpgsqlParameter Uuid(Guid? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid };

    private static NpgsqlParameter Text(string? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text };

    [GeneratedRegex("^[a-z][a-z0-9_]{0,62}$")]
    private static partial Regex TableName();
}
