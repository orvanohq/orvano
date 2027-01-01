using System.Globalization;
using Orvano.Wire.Versions;

namespace Orvano.Cli.Commands.Server;

/// <summary>
/// What an <c>upgrade.json</c> that did not reach its end still asks for (spec 0095, AC-14), and when it asks for nothing
/// any more: an Orvano that runs healthy on the pinned version is never stopped, migrated or restored for it.
/// </summary>
internal static class UpgradeState
{
    /// <summary>Whether a way back began and did not end: the automatic one (status <c>running</c>) or <c>server rollback</c>'s.</summary>
    public static bool GoingBack(UpgradeRecord? record) =>
        record is { Stage: UpgradeStages.RollingBack or UpgradeStages.Restored, Status: not UpgradeStatuses.RolledBack };

    /// <summary>Whether the last upgrade or rollback still needs an end. One that failed before the swap changed nothing.</summary>
    public static bool IsOpen(UpgradeRecord? record) => record is not null
        && (GoingBack(record) || record.Status is UpgradeStatuses.Running or UpgradeStatuses.StartFailed
            || (record.Status == UpgradeStatuses.Failed && UpgradeStages.AtLeast(record.Stage, UpgradeStages.Swapped)));

    /// <summary>What did not end, for a message: <c>the upgrade from 0.3.0 to 0.4.0</c> or <c>the rollback from 0.4.0 to 0.3.0</c>.</summary>
    public static string Name(UpgradeRecord record) => GoingBack(record)
        ? $"the rollback from {record.ToVersion} to {record.FromVersion}"
        : $"the upgrade from {record.FromVersion} to {record.ToVersion}";

    /// <summary>The one command that ends it: <c>server rollback</c> refuses a <c>running</c> record (AC-16), so that one takes the upgrade.</summary>
    public static string HowToEnd(ServerFolder folder, UpgradeRecord record) => record.Status == UpgradeStatuses.Running
        ? $"Finish it with {folder.Command("upgrade")}, run with the CLI of version {record.ToVersion}."
        : $"Finish it with {folder.Command("rollback")}.";

    /// <summary>
    /// The record once <paramref name="pinned"/> runs healthy: the new version's upgrade went through, the old version's
    /// way back is over, and an upgrade cut short before the swap changed nothing (<see langword="null"/>). The same record
    /// while orvano does not run healthy. Writes nothing.
    /// </summary>
    public static async Task<UpgradeRecord?> SettleAsync(ServerStack stack, UpgradeRecord? record, ReleaseVersion pinned, TimeProvider time, CancellationToken cancellationToken)
    {
        if (!IsOpen(record))
        {
            return record;
        }

        var isNew = ReleaseVersion.Parse(record!.ToVersion) == pinned;
        if ((!isNew && ReleaseVersion.Parse(record.FromVersion) != pinned) || !await stack.OrvanoHealthyOnAsync(pinned.ToString(), cancellationToken).ConfigureAwait(false))
        {
            return record;
        }

        var now = time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        return isNew ? record with { Stage = UpgradeStages.Started, Status = UpgradeStatuses.Succeeded, FailureReason = null, FinishedAt = now }
            : GoingBack(record) || UpgradeStages.AtLeast(record.Stage, UpgradeStages.Swapped) ? RolledBack(record, now)
            : null;
    }

    /// <summary>The record at the end of a way back. An automatic one came from a failed migration (AC-13).</summary>
    public static UpgradeRecord RolledBack(UpgradeRecord record, string now) => record with
    {
        Stage = UpgradeStages.Restored,
        Status = UpgradeStatuses.RolledBack,
        FailureReason = record.Status == UpgradeStatuses.Running && GoingBack(record) ? "migration_failed" : record.FailureReason,
        RolledBackAt = now,
        FinishedAt = record.Status == UpgradeStatuses.Running ? now : record.FinishedAt,
    };

    /// <summary>Writes a settled record, or removes the file when nothing is left to say.</summary>
    public static void Write(ServerFolder folder, UpgradeRecord? record)
    {
        if (record is null)
        {
            File.Delete(Path.Combine(folder.Dir, UpgradeFiles.RecordFile));
        }
        else
        {
            UpgradeFiles.WriteRecord(folder, record);
        }
    }
}
