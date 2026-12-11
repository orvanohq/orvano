using Npgsql;
using NpgsqlTypes;
using Orvano.Modules.Email.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.Topics;

/// <summary>The words of spec 0054, AC-3.</summary>
internal static class SubscriptionStates
{
    public const string Subscribed = "subscribed";
    public const string OptedOut = "opted_out";

    public static bool IsState(string? value) => value is Subscribed or OptedOut;
}

/// <summary>Who made a subscription change (spec 0054, AC-3).</summary>
internal static class ChangedBy
{
    public const string User = "user";
    public const string Link = "link";
    public const string Server = "server";
    public const string Console = "console";
}

/// <summary>One user's row on one topic.</summary>
internal sealed record Subscription(EmailTopicId TopicId, UserId UserId, string State, string ChangedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public IReadOnlyList<(string Name, object? Value)> AuditFields() => [("state", State), ("changed_by", ChangedBy)];
}

/// <summary>One topic as a user sees it in their own list (spec 0054, AC-4).</summary>
internal sealed record UserTopic(string Key, string Name, string? Description, bool Subscribed);

/// <summary>
/// Plain Npgsql commands on <c>email.topic_subscriptions</c>. Every caller has set the project's wall in its
/// transaction first.
/// </summary>
internal static class SubscriptionStore
{
    private const string Columns = "topic_id, user_id, state, changed_by, created_at, updated_at";

    /// <summary>The row, locked <c>FOR UPDATE</c>, or <see langword="null"/>.</summary>
    public static async Task<Subscription?> LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailTopicId topic, UserId user,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM email.topic_subscriptions WHERE topic_id = $1 AND user_id = $2 FOR UPDATE",
            connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(topic.Value));
        command.Parameters.Add(EmailSql.Uuid(user.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>Whether the user's row on the topic is <c>subscribed</c> right now.</summary>
    public static async Task<bool> IsSubscribedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailTopicId topic, UserId user,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM email.topic_subscriptions WHERE topic_id = $1 AND user_id = $2 AND state = 'subscribed')", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(topic.Value));
        command.Parameters.Add(EmailSql.Uuid(user.Value));
        return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>Inserts the row when there is none; answers whether it did. A concurrent first insert loses quietly, and the caller reads again.</summary>
    public static async Task<bool> TryInsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, Subscription row,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            INSERT INTO email.topic_subscriptions (topic_id, user_id, project_id, state, changed_by, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, $6, $6) ON CONFLICT (topic_id, user_id) DO NOTHING
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(row.TopicId.Value));
        command.Parameters.Add(EmailSql.Uuid(row.UserId.Value));
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        command.Parameters.Add(EmailSql.Text(row.State));
        command.Parameters.Add(EmailSql.Text(row.ChangedBy));
        command.Parameters.Add(EmailSql.Time(row.UpdatedAt));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    public static async Task UpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Subscription row, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE email.topic_subscriptions SET state = $3, changed_by = $4, updated_at = $5 WHERE topic_id = $1 AND user_id = $2", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(row.TopicId.Value));
        command.Parameters.Add(EmailSql.Uuid(row.UserId.Value));
        command.Parameters.Add(EmailSql.Text(row.State));
        command.Parameters.Add(EmailSql.Text(row.ChangedBy));
        command.Parameters.Add(EmailSql.Time(row.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailTopicId topic, UserId user, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM email.topic_subscriptions WHERE topic_id = $1 AND user_id = $2", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(topic.Value));
        command.Parameters.Add(EmailSql.Uuid(user.Value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>One page of a topic's rows by user ID, optionally in one state.</summary>
    public static async Task<List<Subscription>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailTopicId topic, string? state, Guid? afterUser,
        int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT {Columns} FROM email.topic_subscriptions
             WHERE topic_id = $1 AND ($2::text IS NULL OR state = $2) AND ($3::uuid IS NULL OR user_id > $3)
             ORDER BY user_id LIMIT $4
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(topic.Value));
        command.Parameters.Add(EmailSql.Text(state));
        command.Parameters.Add(EmailSql.NullableUuid(afterUser));
        command.Parameters.Add(EmailSql.Integer(limit));
        var rows = new List<Subscription>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    /// <summary>
    /// One page of the topics a user may see (AC-4), by key: every self service topic, and any other where the user
    /// has a row. <c>subscribed</c> is true only in state <c>subscribed</c>.
    /// </summary>
    public static async Task<List<UserTopic>> ListForUserAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, UserId user,
        string? afterKey, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT t.key, t.name, t.description, coalesce(s.state = 'subscribed', false)
              FROM email.topics t
              LEFT JOIN email.topic_subscriptions s ON s.topic_id = t.id AND s.user_id = $2
             WHERE t.project_id = $1 AND (t.self_service OR s.user_id IS NOT NULL)
               AND ($3::text IS NULL OR t.key COLLATE "C" > $3::text COLLATE "C")
             ORDER BY t.key COLLATE "C" LIMIT $4
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        command.Parameters.Add(EmailSql.Uuid(user.Value));
        command.Parameters.Add(EmailSql.Text(afterKey));
        command.Parameters.Add(EmailSql.Integer(limit));
        var rows = new List<UserTopic>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new UserTopic(reader.GetString(0), reader.GetString(1), EmailSql.NullableString(reader, 2), reader.GetBoolean(3)));
        }

        return rows;
    }

    /// <summary>Deletes every row of a deleted user (spec 0054, AC-25).</summary>
    public static async Task<int> DeleteUserAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project, UserId user, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM email.topic_subscriptions WHERE project_id = $1 AND user_id = $2", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(project.Value));
        command.Parameters.Add(EmailSql.Uuid(user.Value));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Up to <paramref name="limit"/> user IDs of the topic's rows that were <c>subscribed</c> at <paramref name="asOf"/>
    /// and still are, after <paramref name="afterUser"/>, in order (spec 0054, AC-14). Through <paramref name="through"/> when given.
    /// </summary>
    public static async Task<List<Guid>> SnapshotAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, EmailTopicId topic, DateTimeOffset asOf,
        Guid? afterUser, Guid? through, int limit, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT user_id FROM email.topic_subscriptions
             WHERE topic_id = $1 AND state = 'subscribed' AND updated_at <= $2
               AND ($3::uuid IS NULL OR user_id > $3) AND ($4::uuid IS NULL OR user_id <= $4)
             ORDER BY user_id LIMIT $5
            """, connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(topic.Value));
        command.Parameters.Add(EmailSql.Time(asOf));
        command.Parameters.Add(EmailSql.NullableUuid(afterUser));
        command.Parameters.Add(EmailSql.NullableUuid(through));
        command.Parameters.Add(EmailSql.Integer(limit));
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    /// <summary>The number of the topic's rows in state <c>subscribed</c>.</summary>
    public static async Task<int> CountSubscribedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailTopicId topic, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT count(*) FROM email.topic_subscriptions WHERE topic_id = $1 AND state = 'subscribed'", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(topic.Value));
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    /// <summary>
    /// The size of the snapshot at <paramref name="asOf"/> (spec 0056, AC-11 and AC-12): the topic's <c>subscribed</c>
    /// rows with <c>updated_at</c> at or before it, the same rule <see cref="SnapshotAsync"/> pages through.
    /// </summary>
    public static async Task<int> CountSnapshotAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EmailTopicId topic, DateTimeOffset asOf,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM email.topic_subscriptions WHERE topic_id = $1 AND state = 'subscribed' AND updated_at <= $2", connection, transaction);
        command.Parameters.Add(EmailSql.Uuid(topic.Value));
        command.Parameters.Add(EmailSql.Time(asOf));
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    public static NpgsqlParameter UuidArray(IEnumerable<Guid> ids) => new() { Value = ids.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid };

    private static Subscription Read(NpgsqlDataReader reader) => new(
        EmailTopicId.From(reader.GetGuid(0)),
        UserId.From(reader.GetGuid(1)),
        reader.GetString(2),
        reader.GetString(3),
        EmailSql.Timestamp(reader, 4),
        EmailSql.Timestamp(reader, 5));
}
