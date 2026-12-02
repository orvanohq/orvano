using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Accounts;

/// <summary>Reads accounts and their newest session activity from <c>auth</c> (implements <see cref="IAccountDirectory"/>).</summary>
internal sealed class AccountDirectory(NpgsqlDataSource database) : IAccountDirectory
{
    private const string ManySql = """
        SELECT a.id, a.email, a.name, (SELECT max(s.last_seen_at) FROM auth.account_sessions s WHERE s.account_id = a.id)
        FROM auth.accounts a
        WHERE a.id = ANY($1)
        """;

    public async Task<IReadOnlyDictionary<AccountId, AccountSummary>> GetManyAsync(IReadOnlyCollection<AccountId> accountIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountIds);
        var found = new Dictionary<AccountId, AccountSummary>();
        if (accountIds.Count == 0)
        {
            return found;
        }

        await using var command = database.CreateCommand(ManySql);
        command.Parameters.Add(new NpgsqlParameter { Value = accountIds.Select(id => id.Value).Distinct().ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = AccountId.From(reader.GetGuid(0));
            found[id] = new AccountSummary(id, reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3));
        }

        return found;
    }
}
