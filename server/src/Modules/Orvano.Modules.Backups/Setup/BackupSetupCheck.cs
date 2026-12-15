using System.Globalization;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Backups.Persistence;
using Orvano.Modules.Backups.Targets;

namespace Orvano.Modules.Backups.Setup;

/// <summary>What the <c>database</c> check reads before it judges (spec 0092, AC-19).</summary>
/// <param name="Version">The server's <c>server_version</c>.</param>
/// <param name="VersionNum">Its <c>server_version_num</c>.</param>
/// <param name="Enabled">Whether backups are on.</param>
/// <param name="LocalTarget">Whether backups go to the local folder.</param>
/// <param name="FolderWritable">Whether the local folder can be written (always true on S3).</param>
/// <param name="Location">The folder or <c>s3://</c> location, never a credential.</param>
/// <param name="Schedule">The nightly run's next time in its zone, as <c>hh:mm zone</c>.</param>
/// <param name="RetentionDays">Days a backup is kept.</param>
/// <param name="LastSucceeded">The newest instance backup that succeeded.</param>
/// <param name="LastFailed">The newest instance backup that failed.</param>
/// <param name="KeyMissing">Whether the newest succeeded backup's master key is no longer configured.</param>
/// <param name="ClaimedAt">When the instance was claimed, or null while unclaimed.</param>
/// <param name="Now">The time of the check.</param>
internal sealed record BackupFacts(
    string Version,
    int VersionNum,
    bool Enabled,
    bool LocalTarget,
    bool FolderWritable,
    string Location,
    string Schedule,
    int RetentionDays,
    BackupRun? LastSucceeded,
    BackupRun? LastFailed,
    bool KeyMissing,
    DateTimeOffset? ClaimedAt,
    DateTimeOffset Now);

/// <summary>
/// The <c>database</c> setup check (spec 0091, AC-13; spec 0092, AC-19): the server version on the app login, then the
/// instance backups. Lives in the Backups module, which owns the backup facts and is always loaded, so
/// <c>old_version</c> and <c>unreachable</c> work with backups off.
/// </summary>
internal sealed class BackupSetupCheck(
    NpgsqlDataSource dataSource,
    IOptions<BackupsOptions> options,
    BackupKeys keys,
    IInstanceClaim claim,
    TimeProvider time) : ISetupCheck
{
    public const int MinVersionNum = 170000;

    public const int NextMajorVersionNum = 180000;

    /// <summary>How long a new instance may go without a backup before the check asks for attention.</summary>
    public static readonly TimeSpan FirstBackupGrace = TimeSpan.FromHours(26);

    /// <summary>How old the newest backup may be before the check calls it stale.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(48);

    public static IReadOnlyList<string> Ids { get; } = [SetupCheckIds.Database];

    public async Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var now = time.GetUtcNow();
        string version;
        int versionNum;
        BackupRun? succeeded;
        BackupRun? failed;
        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using (var command = new NpgsqlCommand("SELECT current_setting('server_version'), current_setting('server_version_num')::int", connection))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                version = reader.GetString(0);
                versionNum = reader.GetInt32(1);
            }

            succeeded = await RunStore.NewestInstanceAsync(connection, RunStatuses.Succeeded, cancellationToken).ConfigureAwait(false);
            failed = await RunStore.NewestInstanceAsync(connection, RunStatuses.Failed, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            return [SetupCheckResult.Attention(SetupCheckIds.Database, "unreachable", "Orvano could not read from its database.")];
        }

        var claimed = await claim.GetAsync(cancellationToken).ConfigureAwait(false);
        var local = !settings.UsesS3;
        var facts = new BackupFacts(
            version,
            versionNum,
            settings.Enabled,
            local,
            !local || LocalTarget.CanWrite(settings.WorkPath),
            settings.Location,
            NextRun(settings, now),
            settings.RetentionDays,
            succeeded,
            failed,
            succeeded?.MasterKeyId is { } keyId && !keys.IsConfigured(keyId),
            claimed?.ClaimedAt,
            now);
        return [Judge(facts)];
    }

    /// <summary>The result for what the check read, in the order of spec 0092, AC-19.</summary>
    public static SetupCheckResult Judge(BackupFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var shown = facts.Version.Split(' ', 2)[0];
        if (facts.VersionNum < MinVersionNum)
        {
            return Attention("old_version", $"PostgreSQL {shown} answered, but Orvano needs 17 or newer.");
        }

        if (facts.VersionNum >= NextMajorVersionNum)
        {
            return Attention("newer_version", $"PostgreSQL {shown} answered, but the backup tools are PostgreSQL 17, which cannot back up a newer server. Run PostgreSQL 17.");
        }

        var connected = $"PostgreSQL {shown} connected.";
        if (!facts.Enabled)
        {
            return Attention("backups_off", $"{connected} Backups are off (Backups:Enabled is false), so nothing is backed up.");
        }

        if (!facts.FolderWritable)
        {
            return Attention("backup_folder_unwritable", $"{connected} Orvano cannot write to the backup folder {facts.Location}. Run: sudo chown 1654:1654 {facts.Location}");
        }

        if (facts.KeyMissing)
        {
            return Attention("backup_key_missing", $"{connected} The newest backup was made with a master key this server no longer has, so it cannot be restored here. Put that key back in Secrets, or back up now with the current key.");
        }

        var last = facts.LastSucceeded;
        if (facts.LastFailed is { } failed && (last is null || failed.CreatedAt > last.CreatedAt))
        {
            return Attention("backup_failed", string.Create(CultureInfo.InvariantCulture,
                $"{connected} The last backup, {Age(facts.Now - (failed.FinishedAt ?? failed.CreatedAt))} ago, failed: {failed.FailureReason ?? "internal"}."));
        }

        var plan = string.Create(CultureInfo.InvariantCulture, $"Nightly backup at {facts.Schedule} to {facts.Location}, kept {facts.RetentionDays} days.");
        if (last is null)
        {
            return facts.ClaimedAt is not { } claimedAt || facts.Now - claimedAt < FirstBackupGrace
                ? SetupCheckResult.Passed(SetupCheckIds.Database, "backup_pending", $"{connected} {plan} The first backup has not run yet.")
                : Attention("no_backup", $"{connected} {plan} No backup has succeeded yet.");
        }

        var age = facts.Now - (last.FinishedAt ?? last.CreatedAt);
        if (age > StaleAfter)
        {
            return Attention("backup_stale", $"{connected} {plan} The last backup succeeded {Age(age)} ago.");
        }

        var detail = $"{connected} {plan} Last backup {Age(age)} ago.";
        if (facts.LocalTarget)
        {
            detail += " Copy them off this server or use S3 so a lost disk does not take them too.";
        }

        return SetupCheckResult.Passed(SetupCheckIds.Database, "backup_ok", detail);
    }

    /// <summary>A short age: minutes under two hours, hours under two days, else days.</summary>
    public static string Age(TimeSpan age)
    {
        if (age < TimeSpan.Zero)
        {
            age = TimeSpan.Zero;
        }

        return age.TotalHours < 2 ? Plural((int)age.TotalMinutes, "minute")
            : age.TotalDays < 2 ? Plural((int)age.TotalHours, "hour")
            : Plural((int)age.TotalDays, "day");

        static string Plural(int n, string unit) => string.Create(CultureInfo.InvariantCulture, $"{n} {unit}{(n == 1 ? "" : "s")}");
    }

    private static string NextRun(BackupsOptions settings, DateTimeOffset now)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(settings.TimeZone);
        return settings.ParsedSchedule.Next(now) is { } next
            ? string.Create(CultureInfo.InvariantCulture, $"{TimeZoneInfo.ConvertTime(next, zone):HH:mm} {settings.TimeZone}")
            : settings.Schedule;
    }

    private static SetupCheckResult Attention(string reason, string detail) => SetupCheckResult.Attention(SetupCheckIds.Database, reason, detail);
}
