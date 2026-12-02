using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Core;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Invitations;

/// <summary>
/// Revokes every invitation an account made, in the caller's raw transaction (spec 0011): a removed or demoted admin
/// leaves no live invitation behind. Each one gets <c>invitation.revoked</c> and an audit row.
/// </summary>
internal static class InvitationRevoker
{
    /// <summary>
    /// The inviter lock: invite creation, the demotion revoke and the account deletion job take it for the inviting
    /// account before they act, so an invite either commits before a revoke (and is revoked) or sees the new role.
    /// </summary>
    public const string InviterLock = "SELECT pg_advisory_xact_lock(hashtextextended('orvano.inviter:' || $1, 0))";

    private const string DeleteByInviter = "DELETE FROM auth.invitations WHERE invited_by = $1 RETURNING id, email, role";

    public static async Task<int> RevokeByInviterAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IOutboxWriter outbox, IAuditWriter audit,
        AccountId inviter, string reason, OrganizationId? organizationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(audit);
        await using (var lockInviter = new NpgsqlCommand(InviterLock, connection, transaction))
        {
            lockInviter.Parameters.Add(new NpgsqlParameter { Value = inviter.Value.ToString(), NpgsqlDbType = NpgsqlDbType.Text });
            await lockInviter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var revoked = new List<(InvitationId Id, string Email, string Role)>();
        await using (var delete = new NpgsqlCommand(DeleteByInviter, connection, transaction))
        {
            delete.Parameters.Add(new NpgsqlParameter { Value = inviter.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            await using var reader = await delete.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                revoked.Add((InvitationId.From(reader.GetGuid(0)), reader.GetString(1), reader.GetString(2)));
            }
        }

        foreach (var (id, email, role) in revoked)
        {
            await outbox.WriteAsync(connection, transaction, InvitationRevoked.Definition, organizationId, null, null, new InvitationRevoked(id, reason), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, transaction, new AuditEntry(InvitationRevoked.Type, "invitation", id.ToString(), Before(email, role), organizationId, null, now), cancellationToken).ConfigureAwait(false);
        }

        return revoked.Count;
    }

    private static JsonElement Before(string email, string role)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("before");
            writer.WriteString("email", email);
            writer.WriteString("role", role);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }
}
