using System.Net;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using static Orvano.IntegrationTests.AuthTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the audit log tests (spec 0014).</summary>
public static class AuditTestSupport
{
    /// <summary>Reads <c>GET /v1/audit_events?{query}</c> as the session and answers the page after checking <c>200</c>.</summary>
    public static async Task<JsonElement> ListAsync(HttpClient client, TestSession session, string query) =>
        await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/audit_events?" + query, session), TestContext.Current.CancellationToken),
            HttpStatusCode.OK, TestContext.Current.CancellationToken);

    /// <summary>
    /// Inserts one audit row as the owner, the way a test plants history: an action, an actor, a target, a project, a
    /// request, a time and a diff, each optional. Answers the row's ID.
    /// </summary>
    public static async Task<Guid> PlantAsync(
        string owner,
        string action,
        string actorType = "system",
        Guid? actorId = null,
        string? actorName = null,
        string targetType = "thing",
        string? targetId = null,
        Guid? projectId = null,
        Guid? requestId = null,
        DateTimeOffset? at = null,
        string? diff = null)
    {
        var id = Guid.CreateVersion7();
        await using var connection = new NpgsqlConnection(owner);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO core.audit_events (id, actor_type, actor_id, actor_name, action, target_type, target_id, project_id, request_id, occurred_at, diff)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, COALESCE($10, now()), $11)
            """, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = id, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = actorType, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)actorId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)actorName ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = action, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = targetType, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)targetId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)projectId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)requestId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = at is { } time ? time.ToUniversalTime() : DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)diff ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Jsonb });
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        return id;
    }

    /// <summary>The app login's connection string for a host on <paramref name="owner"/>.</summary>
    public static string AppLoginOf(OrvanoAppFactory host, string owner)
    {
        var logins = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Orvano.Infrastructure.Database.DatabaseLogins>(host.Services);
        return new NpgsqlConnectionStringBuilder(owner) { Username = logins.AppUser, Password = logins.AppPassword }.ConnectionString;
    }
}
