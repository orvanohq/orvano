using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;

namespace Orvano.Infrastructure.Secrets;

/// <summary>
/// The core schema's startup task (spec 0009, "Startup"), run in step 6 under the advisory lock: refuse to start when a
/// data key is wrapped by a master key this process does not have, log where the keys stand, and enqueue the rewrap
/// job when any key is not wrapped by the current master key.
/// </summary>
internal sealed partial class SecretsStartup(
    DataKeyStore store,
    MasterKeyring ring,
    TenantContextHolder tenant,
    IJobQueue jobs,
    CommitSignals signals,
    SecretsMetrics metrics,
    ILogger<SecretsStartup> logger)
{
    public const string RewrapDedupeKey = "secrets.rewrap";

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        tenant.Set(Actor.System);
        if (!AesGcm.IsSupported)
        {
            throw new DatabaseStartupException("This platform does not support AES-GCM, which Orvano needs to encrypt secrets.");
        }

        await using var connection = await store.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var counts = await DataKeyStore.CountByMasterKeyAsync(connection, cancellationToken).ConfigureAwait(false);

        var missing = counts.Where(c => !ring.Contains(c.Key)).OrderBy(c => c.Key, StringComparer.Ordinal).ToList();
        if (missing.Count > 0)
        {
            throw new DatabaseStartupException(string.Join(" ", missing.Select(m =>
                $"{m.Value} data keys are wrapped by master key {m.Key}, which is not in Secrets:MasterKey or Secrets:PreviousMasterKeys.")) +
                " Put that key back and start again. Without it those secrets cannot be read.");
        }

        var total = counts.Values.Sum();
        var previous = string.Join(", ", ring.PreviousIds.Select(id => $"{id} ({counts.GetValueOrDefault(id)} data keys)"));
        LogStatus(logger, ring.CurrentId, total, previous.Length == 0 ? "none" : previous);

        foreach (var id in ring.PreviousIds.Where(id => counts.GetValueOrDefault(id) == 0))
        {
            LogNotNeeded(logger, id);
        }

        var stale = counts.Where(c => c.Key != ring.CurrentId).Sum(c => c.Value);
        if (stale > 0)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await jobs.EnqueueAsync(connection, transaction, SecretsJobs.Rewrap, NoPayload.Value, new EnqueueOptions { DedupeKey = RewrapDedupeKey }, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            signals.Flush();
        }

        metrics.Stale(stale);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Secrets: current master key {MasterKeyId}, {DataKeys} data keys; previous master keys: {Previous}")]
    private static partial void LogStatus(ILogger logger, string masterKeyId, long dataKeys, string previous);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Previous master key {MasterKeyId} is no longer needed. Remove it from Secrets:PreviousMasterKeys.")]
    private static partial void LogNotNeeded(ILogger logger, string masterKeyId);
}
