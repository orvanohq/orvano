using System.Data.Common;
using Npgsql;
using NpgsqlTypes;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.AccountReset;

/// <summary>One account's live reset link, read by its token's hash.</summary>
internal sealed record AccountResetRow(AccountId AccountId, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt)
{
    public bool IsLive(DateTimeOffset now) => ExpiresAt > now;
}

/// <summary>
/// <c>auth.account_password_resets</c> (spec 0024): one row per account, holding only the SHA-256 of the newest reset
/// token. Raw SQL on the caller's connection and transaction (EF Core's own, through <c>GetDbConnection</c>, or a raw
/// Npgsql one), so every change lands with the event that describes it.
/// </summary>
internal static class AccountResetStore
{
    /// <summary>Rows deleted by one trim statement.</summary>
    public const int TrimBatchSize = 1000;

    /// <summary>Locks the account row and answers its current password hash, or <see langword="null"/> when it is gone.</summary>
    public static async Task<string?> LockAccountAsync(DbConnection connection, DbTransaction transaction, AccountId accountId, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, "SELECT password_hash FROM auth.accounts WHERE id = $1 FOR UPDATE");
        command.Parameters.Add(Id(accountId));
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    /// <summary>The account's reset row, when it has one.</summary>
    public static async Task<AccountResetRow?> FindByAccountAsync(DbConnection connection, DbTransaction transaction, AccountId accountId, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, "SELECT account_id, created_at, expires_at FROM auth.account_password_resets WHERE account_id = $1");
        command.Parameters.Add(Id(accountId));
        return await ReadAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The row holding this token's hash, live or not, optionally locked.</summary>
    public static async Task<AccountResetRow?> FindAsync(DbConnection connection, DbTransaction? transaction, ResetToken token, bool forUpdate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        await using var command = Command(connection, transaction,
            "SELECT account_id, created_at, expires_at FROM auth.account_password_resets WHERE token_hash = $1" + (forUpdate ? " FOR UPDATE" : ""));
        command.Parameters.Add(new NpgsqlParameter { Value = token.Hash, NpgsqlDbType = NpgsqlDbType.Bytea });
        return await ReadAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Makes or replaces the account's one reset row: only the newest link works.</summary>
    public static async Task ReplaceAsync(DbConnection connection, DbTransaction transaction, AccountId accountId, ResetToken token, EmailId emailId,
        DateTimeOffset now, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        await using var command = Command(connection, transaction, """
            INSERT INTO auth.account_password_resets (account_id, token_hash, email_id, created_at, expires_at)
            VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (account_id) DO UPDATE
                SET token_hash = excluded.token_hash, email_id = excluded.email_id, created_at = excluded.created_at, expires_at = excluded.expires_at
            """);
        command.Parameters.Add(Id(accountId));
        command.Parameters.Add(new NpgsqlParameter { Value = token.Hash, NpgsqlDbType = NpgsqlDbType.Bytea });
        command.Parameters.Add(new NpgsqlParameter { Value = emailId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(Time(now));
        command.Parameters.Add(Time(expiresAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes the account's reset row, so an emailed link stops working. Returns whether there was one.</summary>
    public static async Task<bool> DeleteAsync(DbConnection connection, DbTransaction transaction, AccountId accountId, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, transaction, "DELETE FROM auth.account_password_resets WHERE account_id = $1");
        command.Parameters.Add(Id(accountId));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <summary>Deletes up to <see cref="TrimBatchSize"/> expired rows (spec 0024, AC-14), never one renewed while the delete waited for it. No event: they are already dead.</summary>
    public static async Task<int> TrimBatchAsync(NpgsqlConnection connection, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            DELETE FROM auth.account_password_resets
            WHERE account_id IN (SELECT account_id FROM auth.account_password_resets WHERE expires_at < $1 LIMIT $2)
              AND expires_at < $1
            """, connection);
        command.Parameters.Add(Time(now));
        command.Parameters.Add(new NpgsqlParameter { Value = TrimBatchSize, NpgsqlDbType = NpgsqlDbType.Integer });
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static NpgsqlCommand Command(DbConnection connection, DbTransaction? transaction, string sql) =>
        new(sql, (NpgsqlConnection)connection, (NpgsqlTransaction?)transaction);

    private static async Task<AccountResetRow?> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new AccountResetRow(AccountId.From(reader.GetGuid(0)), reader.GetFieldValue<DateTimeOffset>(1), reader.GetFieldValue<DateTimeOffset>(2))
            : null;
    }

    private static NpgsqlParameter Id(AccountId id) => new() { Value = id.Value, NpgsqlDbType = NpgsqlDbType.Uuid };

    private static NpgsqlParameter Time(DateTimeOffset value) => new() { Value = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };
}
