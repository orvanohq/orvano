using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Accounts;

/// <summary>Reads accounts and their newest session activity from <c>auth</c> (implements <see cref="IAccountDirectory"/>).</summary>
internal sealed class AccountDirectory(NpgsqlDataSource database) : IAccountDirectory
{
    private const string Columns = """
        SELECT a.id, a.email, a.name, (SELECT max(s.last_seen_at) FROM auth.account_sessions s WHERE s.account_id = a.id), a.pending_role
        FROM auth.accounts a
        """;

    private const string ManySql = Columns + " WHERE a.id = ANY($1)";
    private const string OneSql = Columns + " WHERE a.id = $1";
    private const string PendingSql = "SELECT id FROM auth.accounts WHERE pending_role IS NOT NULL ORDER BY created_at, id";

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
            var summary = Read(reader);
            found[summary.Id] = summary;
        }

        return found;
    }

    public async Task<AccountSummary?> GetAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(OneSql);
        command.Parameters.Add(new NpgsqlParameter { Value = accountId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    public async Task<IReadOnlyList<AccountId>> ListPendingAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand(PendingSql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var pending = new List<AccountId>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            pending.Add(AccountId.From(reader.GetGuid(0)));
        }

        return pending;
    }

    private static AccountSummary Read(NpgsqlDataReader reader) =>
        new(AccountId.From(reader.GetGuid(0)), reader.GetString(1), reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
}
