using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Functions.Persistence;
using Orvano.Modules.Functions.Triggers;

namespace Orvano.Modules.Functions.Runs;

/// <summary>
/// <c>functions.trim_runs</c>, every 10 minutes (spec 0062, AC-15): per project, deletes runs past
/// <c>Functions:RunHistory:Retention</c>, past <c>MaxPerFunction</c> for their function and past <c>MaxPerProject</c>, in
/// batches of at most 5,000 rows, and trigger firings past <c>Functions:Triggers:FiringRetention</c> (spec 0064). A named exception to the outbox rule: no event, no audit row.
/// </summary>
internal sealed partial class TrimRunsJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IOptions<FunctionsOptions> options,
    TimeProvider time,
    ILogger<TrimRunsJob> logger) : IJobHandler<NoPayload>
{
    public const int Batch = 5000;

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var settings = options.Value.RunHistory;
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            var before = time.GetUtcNow() - settings.Retention;
            var firingsBefore = time.GetUtcNow() - options.Value.Triggers.FiringRetention;
            var total = 0;
            while (true)
            {
                int deleted;
                await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
                await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (!await projects.HoldAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false))
                    {
                        break;
                    }

                    await FunctionsSql.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
                    deleted = await RunStore.TrimBatchAsync(connection, transaction, project.Id, before, settings.MaxPerFunction, settings.MaxPerProject, Batch,
                        cancellationToken).ConfigureAwait(false);

                    // Spec 0064, AC-17: a firing past FiringRetention belongs to a job that died.
                    deleted += await TriggerStore.TrimFiringsAsync(connection, transaction, project.Id, firingsBefore, Batch, cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                }

                total += deleted;
                if (deleted < Batch)
                {
                    break;
                }
            }

            if (total > 0)
            {
                LogTrimmed(logger, project.Id, total);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed {Count} function runs in project {ProjectId}")]
    private static partial void LogTrimmed(ILogger logger, Orvano.Wire.Ids.ProjectId projectId, int count);
}
