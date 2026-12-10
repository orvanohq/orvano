using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Storage.Blobs;
using Orvano.Modules.Storage.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.Uploads;

/// <summary>
/// <c>storage.uploads.trim</c> (spec 0045, AC-10), every 15 minutes: per project under <c>HoldAsync</c>, deletes the
/// upload rows past <c>expires_at</c> whose lease is free or lapsed, then their partial blobs after the commit. A
/// finished row past its expiry is deleted too; its bytes are the file's now.
/// </summary>
internal sealed partial class UploadTrimJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IBlobStore blobs,
    StorageMetrics metrics,
    TimeProvider time,
    ILogger<UploadTrimJob> logger) : IJobHandler<NoPayload>
{
    /// <summary>Every 15 minutes.</summary>
    public const string Cron = "*/15 * * * *";

    /// <summary>Rows deleted per transaction.</summary>
    public const int BatchSize = 500;

    public static readonly JobDefinition<NoPayload> Definition =
        new("storage.uploads.trim", Cleanup.StorageJsonContext.Default.NoPayload, new JobOptions { MaxConcurrency = 1 });

    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var trimmed = 0;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            List<UploadKey> gone;
            do
            {
                var now = time.GetUtcNow();
                gone = [];
                await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (!await projects.HoldAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false))
                    {
                        // Being deleted: storage.forget_project removes its rows and folder.
                        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    }

                    await StorageSql.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
                    await using var delete = new NpgsqlCommand("""
                        DELETE FROM storage.uploads WHERE id IN (
                            SELECT id FROM storage.uploads
                            WHERE project_id = $1 AND expires_at <= $2 AND (lease_id IS NULL OR lease_until <= $2)
                            ORDER BY expires_at LIMIT $3
                            FOR UPDATE SKIP LOCKED)
                        RETURNING id, bucket_id, state
                        """, connection, transaction);
                    delete.Parameters.Add(new NpgsqlParameter { Value = project.Id.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
                    delete.Parameters.Add(new NpgsqlParameter { Value = now, NpgsqlDbType = NpgsqlDbType.TimestampTz });
                    delete.Parameters.Add(new NpgsqlParameter { Value = BatchSize, NpgsqlDbType = NpgsqlDbType.Integer });
                    var deleted = 0;
                    await using (var reader = await delete.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                    {
                        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                        {
                            deleted++;
                            if (reader.GetString(2) == "receiving")
                            {
                                gone.Add(new UploadKey(project.Id, BucketId.From(reader.GetGuid(1)), UploadId.From(reader.GetGuid(0))));
                            }
                        }
                    }

                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    trimmed += deleted;
                    foreach (var key in gone)
                    {
                        await blobs.DeleteUploadAsync(key, cancellationToken).ConfigureAwait(false);
                    }

                    if (deleted < BatchSize)
                    {
                        break;
                    }
                }
            }
            while (true);
        }

        if (trimmed > 0)
        {
            metrics.Resumable("expired", trimmed);
        }

        LogTrimmed(logger, trimmed);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed {Count} expired resumable uploads")]
    private static partial void LogTrimmed(ILogger logger, int count);
}
