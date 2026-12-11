using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Permissions;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Storage.Access;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Files;
using Orvano.Modules.Storage.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Storage.References;

/// <summary>
/// Answers <see cref="IFileReferences"/> (spec 0051): every question the Database module asks about a file column, decided
/// here with <see cref="StorageAccess"/> and <see cref="SignedLinks"/>, the same code <c>file.sign_url</c> and
/// <c>file.serve</c> run. Each read opens its own short transaction under the project wall, in a scope of its own, so it
/// never joins the caller's tenant transaction.
/// </summary>
internal sealed partial class FileReferences(
    IServiceScopeFactory scopes,
    IKeyedHash hash,
    PublicUrl publicUrl,
    IJobQueue queue,
    IOptions<StorageOptions> options,
    StorageMetrics metrics,
    TimeProvider time,
    ILogger<FileReferences> logger) : IFileReferences
{
    /// <summary>The most file IDs one read sends to Postgres; larger sets go in chunks.</summary>
    public const int ChunkSize = 1_000;

    public async Task<IReadOnlySet<string>> FindBucketsAsync(ProjectId project, IReadOnlyCollection<string> names, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(names);
        var wanted = names.Where(n => BucketLimits.IsWellFormed(n) && n != BucketLimits.ReservedName).Distinct(StringComparer.Ordinal).ToArray();
        if (wanted.Length == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        return await ReadAsync(project, async db => (IReadOnlySet<string>)(await db.Buckets
            .FromSql($"SELECT * FROM storage.buckets WHERE name = ANY({wanted})")
            .AsNoTracking().Select(b => b.Name).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlySet<FileId>> FindReadableAsync(ProjectId project, RulesCaller caller, string bucket, IReadOnlyCollection<FileId> files,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var permission = PermissionCaller.From(caller);
        Found found;
        try
        {
            found = await FindAsync(project, bucket, files, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or DbUpdateException
                                              && !cancellationToken.IsCancellationRequested)
        {
            // Spec 0051, AC-8: the write fails closed. Storage's own database error must not reach the caller's rows
            // error map, which would read it as the tenant statement's (a revoked grant there reads as the table's rules).
            LogCheckFailed(logger, project, bucket, exception.GetType().Name);
            throw new FileCheckFailedException(project, bucket, exception);
        }

        var readable = new HashSet<FileId>();
        if (found.Bucket is null || !StorageAccess.CanSee(permission, found.Bucket))
        {
            return readable;
        }

        foreach (var file in found.Files)
        {
            if (StorageAccess.CanRead(permission, found.Bucket, file.OwnerId?.Value))
            {
                readable.Add(file.Id);
            }
        }

        return readable;
    }

    public async Task<IReadOnlyDictionary<FileId, FileLink>> LinkAsync(ProjectId project, RulesCaller caller, string? bucket, IReadOnlyCollection<FileId> files,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(files);
        var links = new Dictionary<FileId, FileLink>();
        var asked = files.Distinct().ToList();
        if (asked.Count == 0)
        {
            return links;
        }

        Found found;
        try
        {
            found = bucket is null ? new Found(null, []) : await FindAsync(project, bucket, asked, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or DbUpdateException or InvalidOperationException
                                              && !cancellationToken.IsCancellationRequested)
        {
            // Spec 0051, AC-8: the row still answers, with no link.
            LogLinkFailed(logger, project, bucket ?? "", exception.GetType().Name);
            metrics.RowLinks("failed", asked.Count);
            foreach (var id in asked)
            {
                links[id] = new FileLink(id, null, null);
            }

            return links;
        }

        var permission = PermissionCaller.From(caller);
        var byId = found.Files.ToDictionary(f => f.Id);
        var settings = options.Value.RowLinks;
        var expires = RowLinkExpiry.Of(time.GetUtcNow(), settings.Lifetime, settings.Step);
        var (signed, open, none) = (0, 0, 0);
        foreach (var id in asked)
        {
            if (found.Bucket is not { } stored || !byId.TryGetValue(id, out var file))
            {
                links[id] = new FileLink(id, null, null);
                none++;
            }
            else if (stored.Public)
            {
                links[id] = new FileLink(id, publicUrl.Origin + SignedLinks.PathOf(project, stored.Name, id), null);
                open++;
            }
            else if (StorageAccess.CanSee(permission, stored) && StorageAccess.CanRead(permission, stored, file.OwnerId?.Value))
            {
                var signature = SignedLinks.Sign(hash, project, stored.Name, id, file.BlobId, expires);
                var url = $"{publicUrl.Origin}{SignedLinks.PathOf(project, stored.Name, id)}?expires={expires}&signature={signature}";
                links[id] = new FileLink(id, url, DateTimeOffset.FromUnixTimeSeconds(expires));
                signed++;
            }
            else
            {
                links[id] = new FileLink(id, null, null);
                none++;
            }
        }

        metrics.RowLinks("signed", signed);
        metrics.RowLinks("public", open);
        metrics.RowLinks("none", none);
        return links;
    }

    public Task QueueDeleteAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction, RowFilesDeletion deletion,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deletion);
        var npgsqlConnection = connection as NpgsqlConnection ?? throw new ArgumentException("The connection must be an NpgsqlConnection.", nameof(connection));
        var npgsqlTransaction = transaction as NpgsqlTransaction ?? throw new ArgumentException("The transaction must be an NpgsqlTransaction.", nameof(transaction));
        if (deletion.Files.Count == 0)
        {
            return Task.CompletedTask;
        }

        var payload = DeleteRowFiles.From(deletion);
        return queue.EnqueueAsync(npgsqlConnection, npgsqlTransaction, DeleteRowFilesJob.Definition, payload,
            new EnqueueOptions { ProjectId = deletion.ProjectId }, cancellationToken);
    }

    internal sealed record Found(BucketRecord? Bucket, IReadOnlyList<FileRecord> Files);

    private async Task<Found> FindAsync(ProjectId project, string bucketName, IReadOnlyCollection<FileId> files, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        return await ReadAsync(project, async db =>
        {
            var bucket = await BucketEndpoints.FindAsync(db, bucketName, tracked: false, cancellationToken).ConfigureAwait(false);
            if (bucket is null || files.Count == 0)
            {
                return new Found(bucket, []);
            }

            var rows = new List<FileRecord>();
            foreach (var chunk in files.Select(f => f.Value).Distinct().Chunk(ChunkSize))
            {
                var bucketId = bucket.Id.Value;
                rows.AddRange(await db.Files.FromSql($"SELECT * FROM storage.files WHERE bucket_id = {bucketId} AND id = ANY({chunk})")
                    .AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false));
            }

            return new Found(bucket, rows);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> ReadAsync<T>(ProjectId project, Func<StorageDbContext, Task<T>> read, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<StorageDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = StorageSql.Raw(db, transaction);
        await StorageSql.UseProjectAsync(connection, raw, project, cancellationToken).ConfigureAwait(false);
        var result = await read(db).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Row file links for project {ProjectId}, bucket {Bucket} failed ({Error}); the rows answer no link.")]
    private static partial void LogLinkFailed(ILogger logger, ProjectId projectId, string bucket, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The row file check for project {ProjectId}, bucket {Bucket} failed ({Error}); the write is refused.")]
    private static partial void LogCheckFailed(ILogger logger, ProjectId projectId, string bucket, string error);
}

/// <summary>
/// The write check of spec 0051 (AC-4) could not read Storage. It is no database exception on purpose: the request
/// answers <c>internal.error</c> and changes nothing, instead of a rows error mapped from Storage's own failure.
/// </summary>
internal sealed class FileCheckFailedException(ProjectId project, string bucket, Exception inner)
    : Exception($"The file check for project {project}, bucket {bucket} could not read Storage.", inner);
