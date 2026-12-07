using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Security;

/// <summary>A row of <c>auth.security_settings</c> as read: the overrides and the time of the last change.</summary>
internal sealed record StoredSecuritySettings(SecurityOverrides Overrides, DateTimeOffset UpdatedAt);

/// <summary><c>auth.security_settings</c> (spec 0026), raw Npgsql in the caller's transaction under the project's wall.</summary>
internal static class SecuritySettingsStore
{
    /// <summary>The project's row, optionally locked, or <see langword="null"/>. Fields that no longer validate are named in <paramref name="dropped"/>.</summary>
    public static async Task<StoredSecuritySettings?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId,
        bool forUpdate, List<string> dropped, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT overrides::text, updated_at FROM auth.security_settings WHERE project_id = $1{(forUpdate ? " FOR UPDATE" : "")}", connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(projectId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new StoredSecuritySettings(SecurityOverrides.Parse(reader.GetString(0), dropped), reader.GetFieldValue<DateTimeOffset>(1));
    }

    /// <summary>
    /// Takes a transaction level advisory lock on the project's settings, so two first saves take turns even though
    /// neither has a row to lock yet.
    /// </summary>
    public static async Task LockAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = $"orvano.security_settings:{projectId}", NpgsqlDbType = NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task SaveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId projectId, SecurityOverrides overrides,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        await using var command = new NpgsqlCommand("""
            INSERT INTO auth.security_settings (project_id, overrides, updated_at) VALUES ($1, $2, $3)
            ON CONFLICT (project_id) DO UPDATE SET overrides = EXCLUDED.overrides, updated_at = EXCLUDED.updated_at
            """, connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(projectId.Value));
        command.Parameters.Add(new NpgsqlParameter { Value = overrides.ToJson(), NpgsqlDbType = NpgsqlDbType.Jsonb });
        command.Parameters.Add(UserSessionRows.Time(now));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The effective settings of each project (spec 0026, "Settings cache"): read on a miss, kept 30 seconds, dropped when an
/// update commits in this process. "No row" is cached too, as all defaults. Its size is bounded by the number of projects.
/// </summary>
internal sealed partial class SecuritySettingsCache(
    NpgsqlDataSource database,
    IOptions<AuthOptions> options,
    TimeProvider time,
    ILogger<SecuritySettingsCache> logger)
{
    /// <summary>How long a project's settings are kept before they are read again.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<ProjectId, (SecuritySettings Settings, DateTimeOffset Expires)> _entries = new();

    /// <summary>The project's effective settings.</summary>
    public async ValueTask<SecuritySettings> GetAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (_entries.TryGetValue(projectId, out var entry) && entry.Expires > now)
        {
            return entry.Settings;
        }

        var settings = await LoadAsync(projectId, cancellationToken).ConfigureAwait(false);
        _entries[projectId] = (settings, now + Lifetime);
        return settings;
    }

    /// <summary>Forgets the project's settings, after an update committed or the project was deleted.</summary>
    public void Drop(ProjectId projectId) => _entries.TryRemove(projectId, out _);

    /// <summary>Reads the row under the project's wall and resolves it against the instance defaults.</summary>
    public async Task<SecuritySettings> LoadAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        var dropped = new List<string>();
        StoredSecuritySettings? stored;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            stored = await SecuritySettingsStore.ReadAsync(connection, transaction, projectId, forUpdate: false, dropped, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (dropped.Count > 0)
        {
            LogDropped(logger, projectId, string.Join(", ", dropped));
        }

        return SecuritySettings.Resolve(stored?.Overrides ?? SecurityOverrides.None, options.Value, stored?.UpdatedAt);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The security settings of the project {ProjectId} hold values that no longer validate ({Fields}); their defaults apply")]
    private static partial void LogDropped(ILogger logger, ProjectId projectId, string fields);
}
