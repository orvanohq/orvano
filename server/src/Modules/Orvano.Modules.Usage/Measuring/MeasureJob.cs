using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Usage.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Usage.Measuring;

/// <summary>
/// <c>usage.measure</c> (spec 0084, AC-5): every 5 minutes, for every project, asks the owners for its users, storage and
/// failing webhooks and domains, then holds the project and replaces its <c>usage.gauges</c> row. A source that fails
/// keeps that project's previous row; a project deleted meanwhile is skipped. No event (AC-21).
/// </summary>
internal sealed partial class MeasureJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IUserCounts users,
    IStorageTotals storage,
    IFailingWebhooks webhooks,
    IFailingDomains domains,
    UsageMetrics metrics,
    TimeProvider time,
    ILogger<MeasureJob> logger) : IJobHandler<NoPayload>
{
    private const string Upsert =
        """
        INSERT INTO usage.gauges (project_id, users_total, users_active_24h, users_active_7d, storage_bytes, storage_files, failing_webhooks,
                                  failing_domains, measured_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
        ON CONFLICT (project_id) DO UPDATE SET
            users_total = excluded.users_total,
            users_active_24h = excluded.users_active_24h,
            users_active_7d = excluded.users_active_7d,
            storage_bytes = excluded.storage_bytes,
            storage_files = excluded.storage_files,
            failing_webhooks = excluded.failing_webhooks,
            failing_domains = excluded.failing_domains,
            measured_at = excluded.measured_at
        """;

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await MeasureAsync(project.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                // One project's write failing (its hold, a timeout) never stops the run: the rest are still measured,
                // and this project keeps its previous row until the next run.
                metrics.Measured("failed");
                LogWriteFailed(logger, project.Id, exception.GetType().Name);
            }
        }
    }

    /// <summary>Measures one project; for the job and tests.</summary>
    public async Task MeasureAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var source = "users";
        UserCounts userCounts;
        StorageTotals totals;
        int failingWebhooks;
        int failingDomains;
        try
        {
            userCounts = await users.CountAsync(projectId, now.AddHours(-24), now.AddDays(-7), cancellationToken).ConfigureAwait(false);
            source = "storage";
            totals = await storage.MeasureAsync(projectId, cancellationToken).ConfigureAwait(false);
            source = "webhooks";
            failingWebhooks = await webhooks.CountAsync(projectId, cancellationToken).ConfigureAwait(false);
            source = "domains";
            failingDomains = await domains.CountAsync(projectId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            metrics.Measured("failed");
            LogSourceFailed(logger, projectId, source, exception.GetType().Name);
            return;
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await UsageSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            metrics.Measured("gone");
            return;
        }

        await using (var command = new NpgsqlCommand(Upsert, connection, transaction))
        {
            command.Parameters.Add(UsageSql.Uuid(projectId.Value));
            command.Parameters.Add(UsageSql.Bigint(userCounts.Total));
            command.Parameters.Add(UsageSql.Bigint(userCounts.Active24h));
            command.Parameters.Add(UsageSql.Bigint(userCounts.Active7d));
            command.Parameters.Add(UsageSql.Bigint(totals.Bytes));
            command.Parameters.Add(UsageSql.Bigint(totals.Files));
            command.Parameters.Add(UsageSql.Integer(failingWebhooks));
            command.Parameters.Add(UsageSql.Integer(failingDomains));
            command.Parameters.Add(UsageSql.Time(now));
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        metrics.Measured("ok");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Writing project {ProjectId}'s usage measure failed ({Error}): its previous usage row stays")]
    private static partial void LogWriteFailed(ILogger logger, ProjectId projectId, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Measuring project {ProjectId} failed at {Source} ({Error}): its previous usage row stays")]
    private static partial void LogSourceFailed(ILogger logger, ProjectId projectId, string source, string error);
}
