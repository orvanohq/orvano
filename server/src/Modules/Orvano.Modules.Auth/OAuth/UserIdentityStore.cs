using Npgsql;
using NpgsqlTypes;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>
/// <c>auth.user_identities</c> (spec 0022), raw Npgsql in the caller's transaction under the project's wall: at most one
/// identity per project, provider and subject, and at most one per user and provider. Identities go with their user.
/// </summary>
internal static class UserIdentityStore
{
    private const string Columns = "id, project_id, user_id, provider, subject, email, email_verified, name, created_at, last_sign_in_at";

    /// <summary>
    /// Loads <paramref name="user"/>'s identities into it, oldest first, with one query: every answer that holds a user
    /// shows them (spec 0022, "The user body's identities").
    /// </summary>
    public static async Task LoadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, User user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM auth.user_identities WHERE user_id = $1 ORDER BY created_at, id", connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(user.Id.Value));
        var identities = new List<UserIdentity>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                identities.Add(Read(reader));
            }
        }

        user.UseIdentities(identities);
    }

    /// <summary>Spec 0027: loads the identities of every user of a page into them, oldest first, with one query.</summary>
    public static async Task LoadManyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<User> users, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(users);
        if (users.Count == 0)
        {
            return;
        }

        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM auth.user_identities WHERE user_id = ANY($1) ORDER BY created_at, id", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = users.Select(u => u.Id.Value).ToArray(), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid });
        var byUser = new Dictionary<UserId, List<UserIdentity>>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var identity = Read(reader);
                if (!byUser.TryGetValue(identity.UserId, out var list))
                {
                    byUser[identity.UserId] = list = [];
                }

                list.Add(identity);
            }
        }

        foreach (var user in users)
        {
            user.UseIdentities(byUser.TryGetValue(user.Id, out var list) ? list : []);
        }
    }

    /// <summary>Spec 0027: deletes one identity of the user, answering the deleted one or <see langword="null"/>.</summary>
    public static async Task<UserIdentity?> DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserId userId, UserIdentityId identityId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"DELETE FROM auth.user_identities WHERE id = $1 AND user_id = $2 RETURNING {Columns}", connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(identityId.Value));
        command.Parameters.Add(UserSessionRows.Uuid(userId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>The identity of this provider and subject (the wall picks the project), optionally locked, or <see langword="null"/>.</summary>
    public static async Task<UserIdentity?> FindBySubjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string provider, string subject,
        bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM auth.user_identities WHERE provider = $1 AND subject = $2{(forUpdate ? " FOR UPDATE" : "")}", connection, transaction);
        command.Parameters.Add(OAuthProviderStore.Text(provider));
        command.Parameters.Add(OAuthProviderStore.Text(subject));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>The user's identity of this provider, or <see langword="null"/>.</summary>
    public static async Task<UserIdentity?> FindByUserAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserId userId, string provider,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM auth.user_identities WHERE user_id = $1 AND provider = $2", connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(userId.Value));
        command.Parameters.Add(OAuthProviderStore.Text(provider));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserIdentity identity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(identity);
        await using var command = new NpgsqlCommand($"INSERT INTO auth.user_identities ({Columns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)", connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(identity.Id.Value));
        command.Parameters.Add(UserSessionRows.Uuid(identity.ProjectId.Value));
        command.Parameters.Add(UserSessionRows.Uuid(identity.UserId.Value));
        command.Parameters.Add(OAuthProviderStore.Text(identity.Provider));
        command.Parameters.Add(OAuthProviderStore.Text(identity.Subject));
        command.Parameters.Add(OAuthProviderStore.NullableText(identity.Email));
        command.Parameters.Add(new NpgsqlParameter { Value = identity.EmailVerified, NpgsqlDbType = NpgsqlDbType.Boolean });
        command.Parameters.Add(OAuthProviderStore.NullableText(identity.Name));
        command.Parameters.Add(UserSessionRows.Time(identity.CreatedAt));
        command.Parameters.Add(UserSessionRows.Time(identity.LastSignInAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// What a sign in learned about an existing identity: the email and whether it is verified as the provider says now,
    /// the sign in time, and the name when the provider sent one (spec 0022, AC-8). Writes no event of its own.
    /// </summary>
    public static async Task RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserIdentityId id, string? email, bool emailVerified,
        string? name, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE auth.user_identities SET email = $2, email_verified = $3, name = COALESCE($4, name), last_sign_in_at = $5 WHERE id = $1
            """, connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(id.Value));
        command.Parameters.Add(OAuthProviderStore.NullableText(email));
        command.Parameters.Add(new NpgsqlParameter { Value = emailVerified, NpgsqlDbType = NpgsqlDbType.Boolean });
        command.Parameters.Add(OAuthProviderStore.NullableText(name));
        command.Parameters.Add(UserSessionRows.Time(now));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static UserIdentity Read(NpgsqlDataReader reader) => new(
        UserIdentityId.From(reader.GetGuid(0)), ProjectId.From(reader.GetGuid(1)), UserId.From(reader.GetGuid(2)), reader.GetString(3), reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetBoolean(6), reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.GetFieldValue<DateTimeOffset>(8), reader.GetFieldValue<DateTimeOffset>(9));
}
