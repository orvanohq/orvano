using System.Diagnostics.CodeAnalysis;
using Npgsql;
using NpgsqlTypes;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.OAuth;

/// <summary>The providers of spec 0022, by their names in paths, rows and events. Google first wherever both are listed.</summary>
internal static class OAuthProviderNames
{
    public const string Google = UserSession.GoogleMethod;

    public const string Apple = UserSession.AppleMethod;

    /// <summary>Both providers, Google first.</summary>
    public static IReadOnlyList<string> All { get; } = [Google, Apple];

    /// <summary>The provider of an exact, lowercase name.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out string? provider)
    {
        provider = text switch
        {
            Google => Google,
            Apple => Apple,
            _ => null,
        };
        return provider is not null;
    }

    /// <summary>The ISecretProtector purpose of the provider's secret: the client secret for Google, the private key for Apple.</summary>
    public static string SecretPurpose(string provider) =>
        provider == Apple ? "auth.oauth.apple_private_key" : "auth.oauth.google_client_secret";
}

/// <summary>
/// A row of <c>auth.oauth_providers</c> (spec 0022): one project's settings for one provider. <see cref="Secret"/> is
/// <c>ISecretProtector</c> output (project scope, the provider's purpose, context the provider name) and is opened only
/// for one code exchange.
/// </summary>
internal sealed record OAuthProvider(
    ProjectId ProjectId,
    string Provider,
    bool Enabled,
    string ClientId,
    byte[] Secret,
    string? AppleTeamId,
    string? AppleKeyId,
    IReadOnlyList<string> NativeClientIds,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>The settings the audit row compares: never the secret.</summary>
    public IReadOnlyList<(string Name, object? Value)> AuditFields() =>
        [("enabled", Enabled), ("client_id", ClientId), ("apple_team_id", AppleTeamId), ("apple_key_id", AppleKeyId), ("native_client_ids", NativeClientIds)];

    /// <summary>
    /// The audiences a native ID token may carry (spec 0025, AC-1): the client ID, then the native client IDs, compared
    /// ordinal and case sensitive.
    /// </summary>
    public bool AcceptsAudience(string audience) =>
        string.Equals(audience, ClientId, StringComparison.Ordinal) || NativeClientIds.Contains(audience, StringComparer.Ordinal);
}

/// <summary><c>auth.oauth_providers</c>, raw Npgsql in the caller's transaction under the project's wall (spec 0022).</summary>
internal static class OAuthProviderStore
{
    private const string Columns = "project_id, provider, enabled, client_id, secret, apple_team_id, apple_key_id, native_client_ids, created_at, updated_at";

    /// <summary>The project's row for the provider, optionally locked, or <see langword="null"/>.</summary>
    public static async Task<OAuthProvider?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string provider,
        bool forUpdate, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {Columns} FROM auth.oauth_providers WHERE project_id = $1 AND provider = $2{(forUpdate ? " FOR UPDATE" : "")}", connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(projectId.Value));
        command.Parameters.Add(Text(provider));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <summary>The project's rows, keyed by provider.</summary>
    public static async Task<Dictionary<string, OAuthProvider>> ReadAllAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT {Columns} FROM auth.oauth_providers WHERE project_id = $1", connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(projectId.Value));
        var rows = new Dictionary<string, OAuthProvider>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = Read(reader);
            rows[row.Provider] = row;
        }

        return rows;
    }

    /// <summary>
    /// Takes a transaction level advisory lock on the project and provider, so two first saves take turns even though
    /// neither has a row to lock yet.
    /// </summary>
    public static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string provider,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction);
        command.Parameters.Add(Text($"orvano.oauth_provider:{projectId}:{provider}"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OAuthProvider provider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        await using var command = new NpgsqlCommand($"""
            INSERT INTO auth.oauth_providers ({Columns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
            ON CONFLICT (project_id, provider) DO UPDATE SET enabled = EXCLUDED.enabled, client_id = EXCLUDED.client_id, secret = EXCLUDED.secret,
              apple_team_id = EXCLUDED.apple_team_id, apple_key_id = EXCLUDED.apple_key_id, native_client_ids = EXCLUDED.native_client_ids,
              updated_at = EXCLUDED.updated_at
            """, connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(provider.ProjectId.Value));
        command.Parameters.Add(Text(provider.Provider));
        command.Parameters.Add(new NpgsqlParameter { Value = provider.Enabled, NpgsqlDbType = NpgsqlDbType.Boolean });
        command.Parameters.Add(Text(provider.ClientId));
        command.Parameters.Add(new NpgsqlParameter { Value = provider.Secret, NpgsqlDbType = NpgsqlDbType.Bytea });
        command.Parameters.Add(NullableText(provider.AppleTeamId));
        command.Parameters.Add(NullableText(provider.AppleKeyId));
        command.Parameters.Add(new NpgsqlParameter { Value = provider.NativeClientIds.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
        command.Parameters.Add(UserSessionRows.Time(provider.CreatedAt));
        command.Parameters.Add(UserSessionRows.Time(provider.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, string provider,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("DELETE FROM auth.oauth_providers WHERE project_id = $1 AND provider = $2", connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(projectId.Value));
        command.Parameters.Add(Text(provider));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static OAuthProvider Read(NpgsqlDataReader reader) => new(
        ProjectId.From(reader.GetGuid(0)), reader.GetString(1), reader.GetBoolean(2), reader.GetString(3), reader.GetFieldValue<byte[]>(4),
        reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetFieldValue<string[]>(7),
        reader.GetFieldValue<DateTimeOffset>(8), reader.GetFieldValue<DateTimeOffset>(9));

    internal static NpgsqlParameter Text(string value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Text };

    internal static NpgsqlParameter NullableText(string? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text };
}
