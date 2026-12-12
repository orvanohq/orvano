using Npgsql;
using Orvano.Modules.Webhooks.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Webhooks.Delivery;

/// <summary>How a lane's attempt to take an endpoint's lease ended.</summary>
internal enum LeaseTake
{
    /// <summary>The endpoint is gone.</summary>
    Gone,

    /// <summary>A live holder has it; that holder sees the work.</summary>
    Held,

    /// <summary>This lane holds it now.</summary>
    Taken,
}

/// <summary>
/// The endpoint's delivery lease (spec 0058, AC-4, AC-5): <c>dispatch_until</c> and <c>dispatch_token</c> on
/// <c>webhooks.endpoints</c>, read and written under the endpoint's row lock. Part of the named exception to the
/// outbox rule (AC-22).
/// </summary>
internal static class LaneStore
{
    /// <summary>Takes the lease until <paramref name="until"/> unless a holder's lease is still live at <paramref name="now"/>.</summary>
    public static async Task<LeaseTake> TakeAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookId id, DateTimeOffset now, DateTimeOffset until, Guid token, CancellationToken cancellationToken)
    {
        await using (var read = new NpgsqlCommand("SELECT dispatch_until FROM webhooks.endpoints WHERE project_id = $1 AND id = $2 FOR UPDATE", connection, transaction))
        {
            read.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
            read.Parameters.Add(WebhooksSql.Uuid(id.Value));
            await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return LeaseTake.Gone;
            }

            if (WebhooksSql.NullableTime(reader, 0) is { } held && held > now)
            {
                return LeaseTake.Held;
            }
        }

        await SetAsync(connection, transaction, projectId, id, until, token, cancellationToken).ConfigureAwait(false);
        return LeaseTake.Taken;
    }

    /// <summary>Locks the endpoint row and answers whether <paramref name="token"/> still holds the lease (false when the endpoint is gone).</summary>
    public static async Task<bool> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookId id, Guid token, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT dispatch_token FROM webhooks.endpoints WHERE project_id = $1 AND id = $2 FOR UPDATE", connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(id.Value));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is Guid held && held == token;
    }

    /// <summary>Moves the lease's end to <paramref name="until"/>.</summary>
    public static Task ExtendAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookId id, DateTimeOffset until, Guid token, CancellationToken cancellationToken) =>
        SetAsync(connection, transaction, projectId, id, until, token, cancellationToken);

    /// <summary>Gives the lease back when <paramref name="token"/> still holds it.</summary>
    public static async Task ReleaseAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookId id, Guid token, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE webhooks.endpoints SET dispatch_until = NULL, dispatch_token = NULL WHERE project_id = $1 AND id = $2 AND dispatch_token = $3
            """, connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(id.Value));
        command.Parameters.Add(WebhooksSql.Uuid(token));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task SetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, WebhookId id, DateTimeOffset until, Guid token, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("UPDATE webhooks.endpoints SET dispatch_until = $3, dispatch_token = $4 WHERE project_id = $1 AND id = $2", connection, transaction);
        command.Parameters.Add(WebhooksSql.Uuid(projectId.Value));
        command.Parameters.Add(WebhooksSql.Uuid(id.Value));
        command.Parameters.Add(WebhooksSql.Time(until));
        command.Parameters.Add(WebhooksSql.Uuid(token));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
