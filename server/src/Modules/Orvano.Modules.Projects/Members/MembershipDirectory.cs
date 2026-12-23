using System.Data.Common;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Projects.Members;

/// <summary>Reads an account's membership from <c>projects.members</c> (implements <see cref="IMembershipDirectory"/>).</summary>
internal sealed class MembershipDirectory(NpgsqlDataSource database) : IMembershipDirectory
{
    private const string Sql = """
        SELECT m.id, o.id, o.name, o.slug, m.role
        FROM projects.members m JOIN projects.organizations o ON o.id = m.organization_id
        WHERE m.account_id = $1
        ORDER BY m.created_at, m.id
        LIMIT 1
        """;

    public async Task<AccountMembership?> FindByAccountAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(Sql);
        return await ReadAsync(command, accountId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AccountMembership?> HoldByAccountAsync(DbConnection connection, DbTransaction transaction, AccountId accountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(Sql + " FOR SHARE OF m", (NpgsqlConnection)connection, (NpgsqlTransaction)transaction);
        return await ReadAsync(command, accountId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<AccountMembership?> ReadAsync(NpgsqlCommand command, AccountId accountId, CancellationToken cancellationToken)
    {
        command.Parameters.Add(new NpgsqlParameter { Value = accountId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new AccountMembership(MemberId.From(reader.GetGuid(0)), OrganizationId.From(reader.GetGuid(1)), reader.GetString(2), reader.GetString(3), reader.GetString(4))
            : null;
    }

    public async Task<(IReadOnlyList<AccountId> Accounts, int Total)> ListAdminAccountsAsync(OrganizationId organizationId, int limit, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        await using var command = database.CreateCommand("""
            SELECT m.account_id, count(*) OVER ()::int
            FROM projects.members m
            WHERE m.organization_id = $1 AND m.role = 'admin'
            ORDER BY m.account_id
            LIMIT $2
            """);
        command.Parameters.Add(new NpgsqlParameter { Value = organizationId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = limit, NpgsqlDbType = NpgsqlDbType.Integer });
        var accounts = new List<AccountId>();
        var total = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            accounts.Add(AccountId.From(reader.GetGuid(0)));
            total = reader.GetInt32(1);
        }

        return (accounts, total);
    }
}
