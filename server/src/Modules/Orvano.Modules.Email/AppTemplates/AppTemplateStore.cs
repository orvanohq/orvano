using Npgsql;
using Orvano.Modules.Email.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.AppTemplates;

/// <summary>One app email template (spec 0056, AC-1).</summary>
internal sealed record AppTemplate(EmailTemplateId Id, string Key, string Name, string? Description, string Subject, string Text, string? Html,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    /// <summary>The custom variables it uses, sorted.</summary>
    public IReadOnlyList<string> Variables => AppTemplateRules.CustomNames(Subject, Text, Html);

    /// <summary>Whether it fits only a topic send.</summary>
    public bool TopicOnly => AppTemplateRules.TopicOnly(Subject, Text, Html);

    /// <summary>The fields the audit row compares: never the text or the HTML.</summary>
    public IReadOnlyList<(string Name, object? Value)> AuditFields() =>
        [("key", Key), ("name", Name), ("description", Description), ("subject", Subject)];
}

/// <summary>Plain Npgsql commands on <c>email.templates</c>. Every caller has set the project's wall in its transaction first.</summary>
internal static class AppTemplateStore
{
    private const string Columns = "id, key, name, description, subject, text, html, created_at, updated_at";

    public static string LockName(ProjectId project) => $"orvano.email.templates:{project}";

    /// <summary>The template with <paramref name="key"/>, or <see langword="null"/>. <paramref name="lockClause"/> is empty, <c>FOR SHARE</c> or <c>FOR UPDATE</c>.</summary>
    public static async Task<AppTemplate?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, string key, string lockClause,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM email.templates WHERE project_id = $1 AND key = $2 {lockClause}", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        command.Parameters.Add(EmailSql.Text(key));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>One page of templates by key (bytewise), after <paramref name="afterKey"/>.</summary>
    public static async Task<List<AppTemplate>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, string? afterKey, int limit,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {Columns} FROM email.templates
             WHERE project_id = $1 AND ($2::text IS NULL OR key COLLATE "C" > $2::text COLLATE "C")
             ORDER BY key COLLATE "C" LIMIT $3
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        command.Parameters.Add(EmailSql.Text(afterKey));
        command.Parameters.Add(EmailSql.Integer(limit));
        var templates = new List<AppTemplate>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            templates.Add(Read(reader));
        }

        return templates;
    }

    public static async Task<int> CountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT count(*) FROM email.templates WHERE project_id = $1", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>Adds the template; <see langword="false"/> when the key is taken.</summary>
    public static async Task<bool> InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, AppTemplate template, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO email.templates (id, project_id, key, name, description, subject, text, html, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $9)
            ON CONFLICT (project_id, key) DO NOTHING
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(template.Id.Value));
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        command.Parameters.Add(EmailSql.Text(template.Key));
        command.Parameters.Add(EmailSql.Text(template.Name));
        command.Parameters.Add(EmailSql.Text(template.Description));
        command.Parameters.Add(EmailSql.Text(template.Subject));
        command.Parameters.Add(EmailSql.Text(template.Text));
        command.Parameters.Add(EmailSql.Text(template.Html));
        command.Parameters.Add(EmailSql.Time(template.CreatedAt));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public static async Task UpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AppTemplate template, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE email.templates SET name = $2, description = $3, subject = $4, text = $5, html = $6, updated_at = $7 WHERE id = $1", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(template.Id.Value));
        command.Parameters.Add(EmailSql.Text(template.Name));
        command.Parameters.Add(EmailSql.Text(template.Description));
        command.Parameters.Add(EmailSql.Text(template.Subject));
        command.Parameters.Add(EmailSql.Text(template.Text));
        command.Parameters.Add(EmailSql.Text(template.Html));
        command.Parameters.Add(EmailSql.Time(template.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailTemplateId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM email.templates WHERE id = $1", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(id.Value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes every template of the project (spec 0056, AC-18).</summary>
    public static async Task<int> DeleteProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM email.templates WHERE project_id = $1", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static AppTemplate Read(NpgsqlDataReader reader) => new(
        EmailTemplateId.From(reader.GetGuid(0)),
        reader.GetString(1),
        reader.GetString(2),
        EmailSql.NullableString(reader, 3),
        reader.GetString(4),
        reader.GetString(5),
        EmailSql.NullableString(reader, 6),
        EmailSql.Timestamp(reader, 7),
        EmailSql.Timestamp(reader, 8));
}
