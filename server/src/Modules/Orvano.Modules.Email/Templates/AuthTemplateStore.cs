using Npgsql;
using Orvano.Contracts;
using Orvano.Modules.Email.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.Templates;

/// <summary>A project's own version of one auth email, as stored.</summary>
internal sealed record StoredTemplate(AuthEmailKind Kind, TemplateContent Content, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary>
/// Reads and writes <c>email.auth_templates</c> with plain Npgsql. Every call runs in a transaction that already set
/// the project's wall (<see cref="EmailSql.UseProjectAsync"/>), so a project sees only its own rows.
/// </summary>
internal static class AuthTemplateStore
{
    private const string Columns = "kind, subject, html, text, created_at, updated_at";

    /// <summary>The advisory lock name for one project's kind, so two first edits take turns.</summary>
    public static string LockName(ProjectId projectId, AuthEmailKind kind) => $"orvano.email.auth_template:{projectId}:{kind.ToName()}";

    public static async Task<IReadOnlyDictionary<AuthEmailKind, StoredTemplate>> ReadAllAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM email.auth_templates WHERE project_id = $1", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(projectId.Value));
        var rows = new Dictionary<AuthEmailKind, StoredTemplate>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = Read(reader);
            rows[row.Kind] = row;
        }

        return rows;
    }

    public static async Task<StoredTemplate?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, AuthEmailKind kind, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM email.auth_templates WHERE project_id = $1 AND kind = $2", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(projectId.Value));
        command.Parameters.Add(EmailSql.Text(kind.ToName()));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    public static async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, AuthEmailKind kind, TemplateContent content, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO email.auth_templates (project_id, kind, subject, html, text, created_at, updated_at) VALUES ($1, $2, $3, $4, $5, $6, $6)
            ON CONFLICT (project_id, kind) DO UPDATE SET subject = $3, html = $4, text = $5, updated_at = $6
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(projectId.Value));
        command.Parameters.Add(EmailSql.Text(kind.ToName()));
        command.Parameters.Add(EmailSql.Text(content.Subject));
        command.Parameters.Add(EmailSql.Text(content.Html));
        command.Parameters.Add(EmailSql.Text(content.Text));
        command.Parameters.Add(EmailSql.Time(now));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes the project's version of the kind; answers the row it removed, if any.</summary>
    public static async Task<string?> DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, AuthEmailKind kind, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM email.auth_templates WHERE project_id = $1 AND kind = $2 RETURNING subject", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(projectId.Value));
        command.Parameters.Add(EmailSql.Text(kind.ToName()));
        return (string?)await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static StoredTemplate Read(NpgsqlDataReader reader) => new(
        TemplateKinds.FromName(reader.GetString(0)),
        new TemplateContent(reader.GetString(1), reader.GetString(2), reader.GetString(3)),
        EmailSql.Timestamp(reader, 4),
        EmailSql.Timestamp(reader, 5));
}
