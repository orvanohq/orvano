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
        command.Parameters.Add(new NpgsqlParameter { Value = accountId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new AccountMembership(MemberId.From(reader.GetGuid(0)), OrganizationId.From(reader.GetGuid(1)), reader.GetString(2), reader.GetString(3), reader.GetString(4))
            : null;
    }
}
