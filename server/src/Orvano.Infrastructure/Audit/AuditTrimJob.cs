using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Wire.Events;

namespace Orvano.Infrastructure.Audit;

/// <summary>The retention trim's kind and schedule (spec 0014, "The trim job"): hourly at minute 23, UTC.</summary>
internal static class AuditJobs
{
    public const string TrimCron = "23 * * * *";

    public static readonly JobDefinition<NoPayload> Trim = new("audit.trim", PipelineJsonContext.Default.NoPayload,
        new JobOptions { MaxConcurrency = 1, Timeout = TimeSpan.FromMinutes(30) });
}

/// <summary>
/// <c>audit.trim</c>: with <c>Audit:Retention</c> set, removes audit events older than now minus the retention, through
/// <c>core.trim_audit_events</c> (which never removes one younger than 90 days). Each transaction makes up to 20 calls
/// of 5,000 rows and, when it removed any, writes its own <c>audit_log.trimmed</c> event and audit row, so the rows are
/// gone exactly when the record exists. At most 10 transactions a run; the next hour goes on. With no retention it
/// does nothing and writes nothing.
/// </summary>
internal sealed partial class AuditTrimJob(
    NpgsqlDataSource database,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    IOptions<AuditOptions> options,
    AuditMetrics metrics,
    TimeProvider time,
    ILogger<AuditTrimJob> logger) : IJobHandler<NoPayload>
{
    internal const int BatchSize = 5000;
    internal const int BatchesPerTransaction = 20;
    internal const int MaxTransactions = 10;
    internal const int TransactionSize = BatchSize * BatchesPerTransaction;

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        if (options.Value.Retention is not { } retention)
        {
            return;
        }

        var now = time.GetUtcNow();
        var cutoff = now - retention;
        for (var round = 0; round < MaxTransactions; round++)
        {
            var removed = await TrimOnceAsync(now, cutoff, cancellationToken).ConfigureAwait(false);
            if (removed > 0)
            {
                metrics.Trimmed(removed);
                LogTrimmed(logger, removed, cutoff);
            }

            if (removed < TransactionSize)
            {
                return;
            }
        }

        LogLimitReached(logger, MaxTransactions, TransactionSize, cutoff);
    }

    private async Task<int> TrimOnceAsync(DateTimeOffset now, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var removed = 0;
        for (var batch = 0; batch < BatchesPerTransaction; batch++)
        {
            await using var trim = new NpgsqlCommand("SELECT core.trim_audit_events($1, $2)", connection, transaction);
            trim.Parameters.Add(new NpgsqlParameter { Value = cutoff.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz });
            trim.Parameters.Add(new NpgsqlParameter { Value = BatchSize, NpgsqlDbType = NpgsqlDbType.Integer });
            var count = (int)(await trim.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0);
            removed += count;
            if (count < BatchSize)
            {
                break;
            }
        }

        if (removed == 0)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        await outbox.WriteAsync(connection, transaction, AuditLogTrimmed.Definition, null, null, null,
            new AuditLogTrimmed(removed, cutoff), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(AuditLogTrimmed.EventType, "audit_log", null,
            AuditDiff.Of(null, [("removed", removed), ("cutoff", cutoff)]), null, null, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return removed;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed {Rows} audit events older than {Cutoff}")]
    private static partial void LogTrimmed(ILogger logger, int rows, DateTimeOffset cutoff);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The audit trim stopped at its limit of {Transactions} transactions of {Rows} rows with events older than {Cutoff} left; the next run goes on")]
    private static partial void LogLimitReached(ILogger logger, int transactions, int rows, DateTimeOffset cutoff);
}
