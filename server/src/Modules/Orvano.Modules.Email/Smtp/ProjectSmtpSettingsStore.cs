using Npgsql;
using Orvano.Modules.Email.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.Smtp;

/// <summary>
/// Reads and writes a project's own row of <c>email.project_smtp_settings</c> (spec 0054, AC-21) with plain Npgsql. Every
/// caller has set the project's wall in its transaction first (<see cref="EmailSql.UseProjectAsync"/>).
/// </summary>
internal static class ProjectSmtpSettingsStore
{
    /// <summary>The <c>ISecretProtector</c> purpose of a project's SMTP password, under the project's scope.</summary>
    public const string PasswordPurpose = "email.project_smtp.password";

    private const string Columns = "host, port, security, username, password, from_address, from_name, created_at, updated_at";

    /// <summary>The advisory lock name every change of one project's settings takes first.</summary>
    public static string LockName(ProjectId project) => $"orvano.email.project_smtp:{project}";

    public static async Task<SmtpSettings?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM email.project_smtp_settings WHERE project_id = $1", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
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

    public static async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, SmtpSettings settings, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO email.project_smtp_settings (project_id, {Columns}) VALUES ($10, $1, $2, $3, $4, $5, $6, $7, $8, $9)
            ON CONFLICT (project_id) DO UPDATE SET host = $1, port = $2, security = $3, username = $4, password = $5,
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
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<bool> DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM email.project_smtp_settings WHERE project_id = $1", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }
}

/// <summary>The settings one project's email goes through, and whose they are.</summary>
/// <param name="Settings">The settings.</param>
/// <param name="Project">The project when they are its own row, <see langword="null"/> when they are the instance's.</param>
internal sealed record EffectiveSettings(SmtpSettings Settings, ProjectId? Project);

/// <summary>
/// Which settings a project's email uses (spec 0054, AC-22): the project's own row when it has one, else the instance's,
/// with no fallback from one to the other once chosen. The instance table has no wall, so both reads run in the same
/// walled transaction.
/// </summary>
internal static class EffectiveSmtp
{
    /// <summary>The settings, or <see langword="null"/> when neither the project nor the instance has any. The caller has set the wall.</summary>
    public static async Task<EffectiveSettings?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, CancellationToken cancellationToken)
    {
        if (await ProjectSmtpSettingsStore.ReadAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false) is { } own)
        {
            return new EffectiveSettings(own, project);
        }

        return await SmtpSettingsStore.ReadAsync(connection, transaction, cancellationToken).ConfigureAwait(false) is { } instance
            ? new EffectiveSettings(instance, null)
            : null;
    }

    /// <summary>Reads the settings in a short read only transaction of its own.</summary>
    public static async Task<EffectiveSettings?> ReadAsync(NpgsqlDataSource database, ProjectId project, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var settings = await ReadAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return settings;
    }
}
