using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Users;

/// <summary>
/// <see cref="IEndUserDirectory"/> (spec 0054): one read of <c>auth.users</c> on its own connection, in a read only
/// transaction under the project's wall.
/// </summary>
internal sealed class EndUserDirectory(NpgsqlDataSource database) : IEndUserDirectory
{
    private const string Select = """
        SELECT id, email, blocked_at IS NOT NULL FROM auth.users WHERE project_id = $1 AND id = ANY($2)
        """;

    public async Task<IReadOnlyList<EndUserRecipient>> FindRecipientsAsync(ProjectId project, IReadOnlyCollection<UserId> userIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        if (userIds.Count > IEndUserDirectory.MaxPerCall)
        {
            throw new ArgumentException($"At most {IEndUserDirectory.MaxPerCall} user IDs per call.", nameof(userIds));
        }

        if (userIds.Count == 0)
        {
            return [];
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
        {
            await readOnly.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await SigningKeyJobs.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var found = new List<EndUserRecipient>(userIds.Count);
        await using (var command = new NpgsqlCommand(Select, connection, transaction))
        {
            command.Parameters.Add(SigningKeyJobs.Uuid(project.Value));
            command.Parameters.Add(new NpgsqlParameter { Value = userIds.Select(u => u.Value).Distinct().ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                found.Add(new EndUserRecipient(UserId.From(reader.GetGuid(0)), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetBoolean(2)));
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return found;
    }
}
