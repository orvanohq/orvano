using System.Globalization;
using Npgsql;
using Orvano.Contracts;

namespace Orvano.Infrastructure.Setup;

/// <summary>
/// The <c>database</c> setup check (spec 0091, AC-13): reads the server version on the app login. Feature 96 changes it to
/// read the backups as well.
/// </summary>
internal sealed class DatabaseSetupCheck(NpgsqlDataSource dataSource) : ISetupCheck
{
    public const int MinVersionNum = 170000;

    public static IReadOnlyList<string> Ids { get; } = [SetupCheckIds.Database];

    public async Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken cancellationToken)
    {
        string version;
        int versionNum;
        try
        {
            await using var command = dataSource.CreateCommand("SELECT current_setting('server_version'), current_setting('server_version_num')::int");
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            version = reader.GetString(0);
            versionNum = reader.GetInt32(1);
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            return [SetupCheckResult.Attention(SetupCheckIds.Database, "unreachable", "Orvano could not read from its database.")];
        }

        return [Judge(version, versionNum)];
    }

    /// <summary>The result for a server version: its display text (before any space) and its number.</summary>
    public static SetupCheckResult Judge(string version, int versionNum)
    {
        var shown = version.Split(' ', 2)[0];
        return versionNum >= MinVersionNum
            ? SetupCheckResult.Passed(SetupCheckIds.Database, "connected_no_backups", string.Create(CultureInfo.InvariantCulture,
                $"PostgreSQL {shown} answered. Automatic backups come in a later version: until then, back up the database, the volumes and .env by hand."))
            : SetupCheckResult.Attention(SetupCheckIds.Database, "old_version", $"PostgreSQL {shown} answered, but Orvano needs 17 or newer.");
    }
}
