using System.Net;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Auth.Users;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.UserSessions;

/// <summary>
/// The raw statements on <c>auth.users</c> and <c>auth.user_sessions</c> the session flows share (spec 0016). Every one
/// runs in the caller's transaction, with the project wall already set to the session's project.
/// </summary>
internal static class UserSessionRows
{
    /// <summary>The <c>auth.user_sessions</c> columns <see cref="ReadSession"/> expects, in order.</summary>
    public const string SessionColumns = """
        id, project_id, user_id, refresh_token_hash, previous_token_hash, rotated_at, grace_token, sign_in_method, ip, user_agent,
        created_at, last_refreshed_at, expires_at
        """;

    private const string InsertSession = """
        INSERT INTO auth.user_sessions (id, project_id, user_id, refresh_token_hash, sign_in_method, ip, user_agent, created_at, last_refreshed_at, expires_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $8, $9)
        """;

    /// <summary>The <c>auth.users</c> columns <see cref="ReadUserAsync"/> reads, in the order <see cref="ReadUser"/> expects.</summary>
    public const string UserColumns =
        "id, project_id, email, email_normalized, labels, password_hash, password_changed_at, email_verified_at, blocked_at, last_sign_in_at, created_at, updated_at";

    /// <summary>The user, optionally locked <c>FOR UPDATE</c> (starts for one user take turns), or <see langword="null"/>.</summary>
    public static async Task<User?> ReadUserAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserId userId, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {UserColumns} FROM auth.users WHERE id = $1" + (forUpdate ? " FOR UPDATE" : ""), connection, transaction);
        command.Parameters.Add(Uuid(userId.Value));
        return await ReadOneUserAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The project's user with this normalized email (the wall picks the project), optionally locked, or <see langword="null"/>.</summary>
    public static async Task<User?> ReadUserByEmailAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string emailNormalized, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {UserColumns} FROM auth.users WHERE email_normalized = $1" + (forUpdate ? " FOR UPDATE" : ""), connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = emailNormalized, NpgsqlDbType = NpgsqlDbType.Text });
        return await ReadOneUserAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Inserts a new user (spec 0016, and the password columns of spec 0018).</summary>
    public static async Task InsertUserAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, User user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO auth.users (id, project_id, email, email_normalized, labels, password_hash, password_changed_at, email_verified_at, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $9, $5, $6, $7, $8, $8)
            """, connection, transaction);
        insert.Parameters.Add(Uuid(user.Id.Value));
        insert.Parameters.Add(Uuid(user.ProjectId.Value));
        insert.Parameters.Add(NullableText(user.Email));
        insert.Parameters.Add(NullableText(user.EmailNormalized));
        insert.Parameters.Add(NullableText(user.PasswordHash));
        insert.Parameters.Add(NullableTime(user.PasswordChangedAt));
        insert.Parameters.Add(NullableTime(user.EmailVerifiedAt));
        insert.Parameters.Add(Time(user.CreatedAt));
        insert.Parameters.Add(Labels(user.Labels));
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stores every field an admin change touches (spec 0027): the email, labels, password, verified and blocked times,
    /// and <c>updated_at</c>, as the aggregate holds them.
    /// </summary>
    public static async Task UpdateUserAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, User user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        await using var command = new NpgsqlCommand("""
            UPDATE auth.users SET email = $2, email_normalized = $3, labels = $4, password_hash = $5, password_changed_at = $6,
              email_verified_at = $7, blocked_at = $8, updated_at = $9
            WHERE id = $1
            """, connection, transaction);
        command.Parameters.Add(Uuid(user.Id.Value));
        command.Parameters.Add(NullableText(user.Email));
        command.Parameters.Add(NullableText(user.EmailNormalized));
        command.Parameters.Add(Labels(user.Labels));
        command.Parameters.Add(NullableText(user.PasswordHash));
        command.Parameters.Add(NullableTime(user.PasswordChangedAt));
        command.Parameters.Add(NullableTime(user.EmailVerifiedAt));
        command.Parameters.Add(NullableTime(user.BlockedAt));
        command.Parameters.Add(Time(user.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Spec 0027, AC-15: records a session start, riding on its <c>user_session.created</c>. <c>updated_at</c> does not move.</summary>
    public static async Task SetLastSignInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserId userId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("UPDATE auth.users SET last_sign_in_at = $2 WHERE id = $1", connection, transaction);
        command.Parameters.Add(Uuid(userId.Value));
        command.Parameters.Add(Time(now));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<User?> ReadOneUserAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadUser(reader) : null;
    }

    /// <summary>A user from a row of <see cref="UserColumns"/>.</summary>
    public static User ReadUser(NpgsqlDataReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return User.FromRow(UserId.From(reader.GetGuid(0)), ProjectId.From(reader.GetGuid(1)),
            reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
            [.. reader.GetFieldValue<string[]>(4)],
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
            reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
            reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
            reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
            reader.GetFieldValue<DateTimeOffset>(10), reader.GetFieldValue<DateTimeOffset>(11));
    }

    /// <summary>The session, optionally locked <c>FOR UPDATE</c>, or <see langword="null"/>.</summary>
    public static async Task<UserSession?> ReadSessionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserSessionId sessionId, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {SessionColumns} FROM auth.user_sessions WHERE id = $1" + (forUpdate ? " FOR UPDATE" : ""), connection, transaction);
        command.Parameters.Add(Uuid(sessionId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadSession(reader) : null;
    }

    /// <summary>The user's sessions in the project, oldest <c>last_refreshed_at</c> first, locked <c>FOR UPDATE</c>.</summary>
    public static async Task<List<UserSession>> LockUserSessionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserId userId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {SessionColumns} FROM auth.user_sessions WHERE user_id = $1 ORDER BY last_refreshed_at, id FOR UPDATE", connection, transaction);
        command.Parameters.Add(Uuid(userId.Value));
        var sessions = new List<UserSession>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            sessions.Add(ReadSession(reader));
        }

        return sessions;
    }

    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        await using var command = new NpgsqlCommand(InsertSession, connection, transaction);
        command.Parameters.Add(Uuid(session.Id.Value));
        command.Parameters.Add(Uuid(session.ProjectId.Value));
        command.Parameters.Add(Uuid(session.UserId.Value));
        command.Parameters.Add(new NpgsqlParameter { Value = session.RefreshTokenHash, NpgsqlDbType = NpgsqlDbType.Bytea });
        command.Parameters.Add(new NpgsqlParameter { Value = session.SignInMethod, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)session.Ip ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Inet });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)session.UserAgent ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
        command.Parameters.Add(Time(session.CreatedAt));
        command.Parameters.Add(Time(session.ExpiresAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes one session; answers whether it was there.</summary>
    public static async Task<bool> DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserSessionId sessionId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM auth.user_sessions WHERE id = $1", connection, transaction);
        command.Parameters.Add(Uuid(sessionId.Value));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>Deletes every session of the user in the project; answers the IDs it deleted.</summary>
    public static async Task<List<UserSessionId>> DeleteAllAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserId userId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM auth.user_sessions WHERE user_id = $1 RETURNING id", connection, transaction);
        command.Parameters.Add(Uuid(userId.Value));
        var ids = new List<UserSessionId>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(UserSessionId.From(reader.GetGuid(0)));
        }

        return ids;
    }

    /// <summary>Deletes every session of the user but <paramref name="keep"/>, answering the IDs it deleted.</summary>
    public static async Task<List<UserSessionId>> DeleteAllButAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserId userId, UserSessionId keep, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM auth.user_sessions WHERE user_id = $1 AND id <> $2 RETURNING id", connection, transaction);
        command.Parameters.Add(Uuid(userId.Value));
        command.Parameters.Add(Uuid(keep.Value));
        var ids = new List<UserSessionId>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            ids.Add(UserSessionId.From(reader.GetGuid(0)));
        }

        return ids;
    }

    /// <summary>Stores the user's password hash, its time, and the email verified time, as the aggregate holds them.</summary>
    public static async Task UpdateCredentialsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, User user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        await using var command = new NpgsqlCommand(
            "UPDATE auth.users SET password_hash = $2, password_changed_at = $3, email_verified_at = $4, updated_at = $5 WHERE id = $1",
            connection, transaction);
        command.Parameters.Add(Uuid(user.Id.Value));
        command.Parameters.Add(NullableText(user.PasswordHash));
        command.Parameters.Add(NullableTime(user.PasswordChangedAt));
        command.Parameters.Add(NullableTime(user.EmailVerifiedAt));
        command.Parameters.Add(Time(user.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes <c>user_session.ended</c> and its audit row for one session.</summary>
    public static async Task WriteEndedAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction transaction,
        OrganizationId organizationId, ProjectId projectId, UserSessionId sessionId, UserId userId, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await outbox.WriteAsync(connection, transaction, UserSessionEnded.Definition, organizationId, projectId, null,
            new UserSessionEnded(sessionId, userId, projectId, reason), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(UserSessionEnded.Type, "user_session", sessionId.ToString(),
            AuditDiff.Of([("user_id", userId.ToString())], [("reason", reason)]), organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes <c>user_session.created</c> and its audit row.</summary>
    public static async Task WriteCreatedAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction transaction,
        OrganizationId organizationId, UserSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        await outbox.WriteAsync(connection, transaction, UserSessionCreated.Definition, organizationId, session.ProjectId, null,
            new UserSessionCreated(session.Id, session.UserId, session.ProjectId, session.SignInMethod), session.CreatedAt, cancellationToken).ConfigureAwait(false);
        JsonElement diff = AuditDiff.Of(null, [("user_id", session.UserId.ToString()), ("sign_in_method", session.SignInMethod), ("expires_at", session.ExpiresAt)]);
        await audit.WriteAsync(connection, transaction, new AuditEntry(UserSessionCreated.Type, "user_session", session.Id.ToString(),
            diff, organizationId, session.ProjectId, session.CreatedAt), cancellationToken).ConfigureAwait(false);
    }

    public static NpgsqlParameter Uuid(Guid value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Uuid };

    public static NpgsqlParameter Time(DateTimeOffset value) => new() { Value = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };

    public static NpgsqlParameter NullableTime(DateTimeOffset? value) =>
        new() { Value = value is { } v ? v.ToUniversalTime() : DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz };

    public static NpgsqlParameter Labels(IEnumerable<string> labels) => new() { Value = labels.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text };

    public static NpgsqlParameter NullableText(string? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text };

    /// <summary>A session from a row of <see cref="SessionColumns"/>.</summary>
    public static UserSession ReadSession(NpgsqlDataReader reader) => new()
    {
        Id = UserSessionId.From(reader.GetGuid(0)),
        ProjectId = ProjectId.From(reader.GetGuid(1)),
        UserId = UserId.From(reader.GetGuid(2)),
        RefreshTokenHash = (byte[])reader.GetValue(3),
        PreviousTokenHash = reader.IsDBNull(4) ? null : (byte[])reader.GetValue(4),
        RotatedAt = reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
        GraceToken = reader.IsDBNull(6) ? null : (byte[])reader.GetValue(6),
        SignInMethod = reader.GetString(7),
        Ip = reader.IsDBNull(8) ? null : reader.GetFieldValue<IPAddress>(8),
        UserAgent = reader.IsDBNull(9) ? null : reader.GetString(9),
        CreatedAt = reader.GetFieldValue<DateTimeOffset>(10),
        LastRefreshedAt = reader.GetFieldValue<DateTimeOffset>(11),
        ExpiresAt = reader.GetFieldValue<DateTimeOffset>(12),
    };
}
