using Npgsql;
using Orvano.Modules.Email.Persistence;

namespace Orvano.Modules.Email.Smtp;

/// <summary>Reads and writes the one row of <c>email.smtp_settings</c> with plain Npgsql.</summary>
internal static class SmtpSettingsStore
{
    /// <summary>The advisory lock every settings change takes first, so two first saves cannot both insert.</summary>
    public const string LockName = "orvano.email.smtp_settings";

    private const string Columns = "host, port, security, username, password, from_address, from_name, created_at, updated_at";

    public static async Task<SmtpSettings?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM email.smtp_settings WHERE singleton", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new SmtpSettings(
            reader.GetString(0),
            reader.GetInt32(1),
            SmtpSecurities.FromName(reader.GetString(2)),
            EmailSql.NullableString(reader, 3),
            reader.IsDBNull(4) ? null : reader.GetFieldValue<byte[]>(4),
            reader.GetString(5),
            EmailSql.NullableString(reader, 6),
            EmailSql.Timestamp(reader, 7),
            EmailSql.Timestamp(reader, 8));
    }

    /// <summary>Reads the settings on a connection of its own, outside any transaction.</summary>
    public static async Task<SmtpSettings?> ReadAsync(NpgsqlDataSource database, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ReadAsync(connection, null, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<bool> ExistsAsync(NpgsqlDataSource database, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM email.smtp_settings)", connection);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public static async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SmtpSettings settings, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO email.smtp_settings (singleton, {Columns}) VALUES (true, $1, $2, $3, $4, $5, $6, $7, $8, $9)
            ON CONFLICT (singleton) DO UPDATE SET host = $1, port = $2, security = $3, username = $4, password = $5,
                from_address = $6, from_name = $7, updated_at = $9
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Text(settings.Host));
        command.Parameters.Add(EmailSql.Integer(settings.Port));
        command.Parameters.Add(EmailSql.Text(settings.Security.ToName()));
        command.Parameters.Add(EmailSql.Text(settings.Username));
        command.Parameters.Add(EmailSql.Bytes(settings.ProtectedPassword));
        command.Parameters.Add(EmailSql.Text(settings.FromAddress));
        command.Parameters.Add(EmailSql.Text(settings.FromName));
        command.Parameters.Add(EmailSql.Time(settings.CreatedAt));
        command.Parameters.Add(EmailSql.Time(settings.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<bool> DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM email.smtp_settings WHERE singleton", connection, transaction);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }
}
