using Npgsql;
using Orvano.Modules.Email.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.Topics;

/// <summary>One email topic (spec 0054, AC-1).</summary>
internal sealed record Topic(EmailTopicId Id, string Key, string Name, string? Description, bool SelfService, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    /// <summary>The fields the audit row compares.</summary>
    public IReadOnlyList<(string Name, object? Value)> AuditFields() =>
        [("key", Key), ("name", Name), ("description", Description), ("self_service", SelfService)];
}

/// <summary>
/// Plain Npgsql commands on <c>email.topics</c>. Every caller has set the project's wall in its transaction first
/// (<see cref="EmailSql.UseProjectAsync"/>).
/// </summary>
internal static class TopicStore
{
    private const string Columns = "id, key, name, description, self_service, created_at, updated_at";

    public const string KeyIndex = "ux_topics_project_id_key";

    /// <summary>The topic with <paramref name="key"/>, or <see langword="null"/>. <paramref name="lockClause"/> is empty, <c>FOR SHARE</c> or <c>FOR UPDATE</c>.</summary>
    public static async Task<Topic?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, string key, string lockClause,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM email.topics WHERE project_id = $1 AND key = $2 {lockClause}", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        command.Parameters.Add(EmailSql.Text(key));
        return await ReadOneAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The topic with <paramref name="id"/>, or <see langword="null"/>.</summary>
    public static async Task<Topic?> FindByIdAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailTopicId id, string lockClause, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM email.topics WHERE id = $1 {lockClause}", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(id.Value));
        return await ReadOneAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One page of topics by key, after <paramref name="afterKey"/>; <paramref name="limit"/> rows at most.</summary>
    public static async Task<List<Topic>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, string? afterKey, int limit,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {Columns} FROM email.topics
             WHERE project_id = $1 AND ($2::text IS NULL OR key COLLATE "C" > $2::text COLLATE "C")
             ORDER BY key COLLATE "C" LIMIT $3
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        command.Parameters.Add(EmailSql.Text(afterKey));
        command.Parameters.Add(EmailSql.Integer(limit));
        var topics = new List<Topic>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            topics.Add(Read(reader));
        }

        return topics;
    }

    public static async Task<int> CountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT count(*) FROM email.topics WHERE project_id = $1", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>The <c>subscribed</c> count of each topic in <paramref name="ids"/>, in one grouped query; a topic with none is absent.</summary>
    public static async Task<Dictionary<Guid, int>> SubscriberCountsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<Guid, int>();
        if (ids.Count == 0)
        {
            return counts;
        }

        await using var command = new NpgsqlCommand(
            "SELECT topic_id, count(*) FROM email.topic_subscriptions WHERE topic_id = ANY($1) AND state = 'subscribed' GROUP BY topic_id",
            connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = ids.ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            counts[reader.GetGuid(0)] = (int)reader.GetInt64(1);
        }

        return counts;
    }

    /// <summary>Adds the topic; <see langword="false"/> when the key is taken.</summary>
    public static async Task<bool> InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, Topic topic, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO email.topics (id, project_id, key, name, description, self_service, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $7)
            ON CONFLICT (project_id, key) DO NOTHING
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(topic.Id.Value));
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        command.Parameters.Add(EmailSql.Text(topic.Key));
        command.Parameters.Add(EmailSql.Text(topic.Name));
        command.Parameters.Add(EmailSql.Text(topic.Description));
        command.Parameters.Add(new NpgsqlParameter { Value = topic.SelfService, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Boolean });
        command.Parameters.Add(EmailSql.Time(topic.CreatedAt));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public static async Task UpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Topic topic, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE email.topics SET name = $2, description = $3, self_service = $4, updated_at = $5 WHERE id = $1", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(topic.Id.Value));
        command.Parameters.Add(EmailSql.Text(topic.Name));
        command.Parameters.Add(EmailSql.Text(topic.Description));
        command.Parameters.Add(new NpgsqlParameter { Value = topic.SelfService, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Boolean });
        command.Parameters.Add(EmailSql.Time(topic.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes the topic; its subscription rows go with it (foreign key cascade).</summary>
    public static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailTopicId id, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM email.topics WHERE id = $1", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(id.Value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<Topic?> ReadOneAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    private static Topic Read(NpgsqlDataReader reader) => new(
        EmailTopicId.From(reader.GetGuid(0)),
        reader.GetString(1),
        reader.GetString(2),
        EmailSql.NullableString(reader, 3),
        reader.GetBoolean(4),
        EmailSql.Timestamp(reader, 5),
        EmailSql.Timestamp(reader, 6));

    /// <summary>Deletes every topic of the project; their subscription rows go with them.</summary>
    public static async Task<int> DeleteProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM email.topics WHERE project_id = $1", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
