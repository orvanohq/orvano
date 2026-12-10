using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Storage.Blobs;
using Orvano.Modules.Storage.Cleanup;
using Orvano.Modules.Storage.Persistence;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Storage.Buckets;

/// <summary>A bucket to create in the project in <c>Orvano-Project</c>.</summary>
internal sealed class CreateBucketRequest
{
    /// <summary>1 to 63 characters: lowercase letters, digits, <c>_</c> and <c>-</c>, starting with a letter or digit; not <c>buckets</c>. It never changes.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Name { get; init; }

    /// <summary>The largest file the bucket takes, in bytes: 1 to the instance's <c>Storage:MaxFileSize</c>. Default 50 MiB, or less when the instance allows less.</summary>
    public long? MaxFileSize { get; init; }

    /// <summary>The file types the bucket takes, each <c>type/subtype</c> or <c>type/*</c> in lowercase, at most 100. Empty or left out takes every type.</summary>
    public IReadOnlyList<string?>? AllowedMimeTypes { get; init; }

    /// <summary>Whether the bucket is public. Stored now; it grants nothing until bucket rules arrive (feature 43). Default false.</summary>
    public bool? Public { get; init; }
}

/// <summary>A change to a bucket. Its name never changes; fields left out stay.</summary>
internal sealed class UpdateBucketRequest
{
    /// <summary>A new size limit in bytes. Files already stored are not checked again.</summary>
    public Optional<long?> MaxFileSize { get; init; }

    /// <summary>New allowed types; an empty list takes every type. Files already stored are not checked again.</summary>
    public Optional<IReadOnlyList<string?>?> AllowedMimeTypes { get; init; }

    /// <summary>A new public flag.</summary>
    public Optional<bool?> Public { get; init; }
}

/// <summary>A storage bucket: a named place for files with a size limit and the types it takes.</summary>
/// <param name="Id">The bucket.</param>
/// <param name="Name">Its name, which is also its key in every storage path. It never changes.</param>
/// <param name="MaxFileSize">The largest file it takes, in bytes. One upload request also stops at the instance's Storage:MaxUploadSize.</param>
/// <param name="AllowedMimeTypes">The types it takes, sorted; empty takes every type.</param>
/// <param name="Public">Whether the bucket is public. It grants nothing until bucket rules arrive.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When its settings last changed.</param>
internal sealed record Bucket(BucketId Id, string Name, long MaxFileSize, IReadOnlyList<string> AllowedMimeTypes, bool Public, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static Bucket From(BucketRecord bucket) =>
        new(bucket.Id, bucket.Name, bucket.MaxFileSize, bucket.AllowedMimeTypes, bucket.Public, bucket.CreatedAt, bucket.UpdatedAt);
}

/// <summary>
/// The bucket endpoints (spec 0041, "API surface"): <c>/v1/storage/buckets</c>, <c>management</c>, in the project the
/// <c>Orvano-Project</c> header names. Every read and write runs in a <see cref="StorageDbContext"/> transaction, so
/// the project wall shows the project's own buckets only.
/// </summary>
internal static class BucketEndpoints
{
    private const string ListBucketsTool = """
        List the project's storage buckets, ordered by name, one page at a time (limit 1 to 200, default 50; pass the answer's next_cursor as cursor for the next page). Each bucket shows its size limit in bytes, the file types it takes (empty takes every type) and its public flag. To see a bucket's files use list_files; an agent token without admin gets bucket_not_found there until bucket rules exist.
        """;

    private const string CreateBucketTool = """
        Create a storage bucket in the project. name: 1 to 63 characters, lowercase letters, digits, _ and -, starting with a letter or digit; not buckets; it never changes. max_file_size: the largest file in bytes (default 50 MiB). allowed_mime_types: the types it takes, such as ["image/png", "image/*"]; leave it out to take every type. public: stored, but grants nothing until bucket rules exist. Files are uploaded by app code with a server key, not by this tool.
        """;

    public static void Map(RouteGroupBuilder buckets)
    {
        buckets.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.StorageRead)
            .WithName("bucket.list")
            .WithSummary("List the project's buckets, ordered by name.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound)
            .McpTool("list_buckets", "List buckets", ListBucketsTool);

        buckets.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.StorageWrite)
            .WithName("bucket.create")
            .WithSummary("Create a bucket with a size limit, the file types it takes and a public flag.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, StorageErrors.BucketExists, StorageErrors.BucketLimitReached, AccessErrors.CsrfFailed)
            .McpTool("create_bucket", "Create a bucket", CreateBucketTool);

        buckets.MapGet("/{bucket}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.StorageRead)
            .WithName("bucket.get")
            .WithSummary("Get one of the project's buckets by name.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, StorageErrors.BucketNotFound);

        buckets.MapPatch("/{bucket}", UpdateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.StorageWrite)
            .WithName("bucket.update")
            .WithSummary("Change a bucket's size limit, allowed types or public flag. Its name never changes, and stored files are not checked again.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, StorageErrors.BucketNotFound, AccessErrors.CsrfFailed);

        buckets.MapDelete("/{bucket}", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("bucket.delete")
            .WithSummary("Delete a bucket and every file in it. The bytes leave the disk shortly after.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, StorageErrors.BucketNotFound, AccessErrors.CsrfFailed);
    }

    private static async Task<Ok<Page<Bucket>>> ListAsync(PageRequest page, StorageDbContext db, CancellationToken cancellationToken)
    {
        string? after = null;
        if (page.AfterKeys(1) is { } keys)
        {
            if (keys[0].ValueKind != System.Text.Json.JsonValueKind.String)
            {
                throw PageRequest.InvalidCursor();
            }

            after = keys[0].GetString();
        }

        List<BucketRecord> rows;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            rows = await db.Buckets
                .FromSql($"SELECT * FROM storage.buckets WHERE ({after}::text IS NULL OR name > {after}::text) ORDER BY name COLLATE \"C\" LIMIT {page.Limit + 1}")
                .AsNoTracking()
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return TypedResults.Ok(page.ToPage([.. rows.Select(Bucket.From)], b => [b.Name]));
    }

    private static async Task<Results<Created<Bucket>, ProblemResult>> CreateAsync(
        CreateBucketRequest request,
        StorageDbContext db,
        ITenantContext tenant,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IOptions<StorageOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var errors = new List<FieldError>();
        if (BucketRules.CheckName(request.Name) is { } nameError)
        {
            errors.Add(nameError);
        }

        var maxFileSize = request.MaxFileSize ?? settings.DefaultBucketFileSize;
        if (BucketRules.CheckMaxFileSize(maxFileSize, settings.MaxFileSize) is { } sizeError)
        {
            errors.Add(sizeError);
        }

        string[] allowed = [];
        if (request.AllowedMimeTypes is { } types && BucketRules.CheckAllowedMimeTypes(types, out allowed) is { } typesError)
        {
            errors.Add(typesError);
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var projectId = StorageSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        var bucket = BucketRecord.Create(projectId, request.Name, maxFileSize, allowed, request.Public ?? false, now);
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = StorageSql.Raw(db, transaction);

            // A create waits for, or loses to, a delete of the project; two creates in one project take turns before
            // they count, so the cap holds.
            if (!await projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
            {
                return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
            }

            await StorageSql.LockBucketsAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
            var limit = settings.MaxBucketsPerProject;
            if (await db.Buckets.CountAsync(cancellationToken).ConfigureAwait(false) >= limit)
            {
                return StorageErrors.BucketLimitReached.Problem($"The project already holds {limit} buckets, the most this instance allows (Storage:MaxBucketsPerProject).");
            }

            if (await db.Buckets.AnyAsync(b => b.Name == bucket.Name, cancellationToken).ConfigureAwait(false))
            {
                return NameTaken(bucket.Name);
            }

            db.Buckets.Add(bucket);
            try
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException exception) when (StorageSql.IsUniqueViolation(exception, StorageSql.BucketNameIndex))
            {
                return NameTaken(bucket.Name);
            }

            await outbox.WriteAsync(connection, raw, BucketCreated.Definition, tenant.OrganizationId, projectId, null,
                new BucketCreated(bucket.Id, bucket.Name, bucket.MaxFileSize, bucket.AllowedMimeTypes, bucket.Public), now, cancellationToken).ConfigureAwait(false);
            await audit.WriteAsync(connection, raw, new AuditEntry(BucketCreated.Type, "bucket", bucket.Id.ToString(),
                AuditDiff.Of(null, bucket.Fields()), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        return ApiResults.Created($"/v1/storage/buckets/{bucket.Name}", Bucket.From(bucket));
    }

    private static async Task<Results<Ok<Bucket>, ProblemResult>> GetAsync(
        [FromRoute(Name = "bucket")] string name,
        StorageDbContext db,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var bucket = await FindAsync(db, name, tracked: false, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return bucket is null ? NotFound(name) : TypedResults.Ok(Bucket.From(bucket));
    }

    private static async Task<Results<Ok<Bucket>, ProblemResult>> UpdateAsync(
        [FromRoute(Name = "bucket")] string name,
        UpdateBucketRequest request,
        StorageDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        IOptions<StorageOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var errors = new List<FieldError>();
        long? maxFileSize = null;
        if (request.MaxFileSize.HasValue)
        {
            if (request.MaxFileSize.Value is not { } size)
            {
                errors.Add(new FieldError("body", "max_file_size", "required", "A bucket always has a size limit; leave the field out to keep it."));
            }
            else if (BucketRules.CheckMaxFileSize(size, settings.MaxFileSize) is { } sizeError)
            {
                errors.Add(sizeError);
            }
            else
            {
                maxFileSize = size;
            }
        }

        string[]? allowed = null;
        if (request.AllowedMimeTypes.HasValue)
        {
            if (BucketRules.CheckAllowedMimeTypes(request.AllowedMimeTypes.Value ?? [], out var normalized) is { } typesError)
            {
                errors.Add(typesError);
            }
            else
            {
                allowed = normalized;
            }
        }

        bool? isPublic = null;
        if (request.Public.HasValue)
        {
            if (request.Public.Value is not { } flag)
            {
                errors.Add(new FieldError("body", "public", "required", "public is true or false; leave the field out to keep it."));
            }
            else
            {
                isPublic = flag;
            }
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var projectId = StorageSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = StorageSql.Raw(db, transaction);
        var bucket = await FindAsync(db, name, tracked: true, cancellationToken, forUpdate: true).ConfigureAwait(false);
        if (bucket is null)
        {
            return NotFound(name);
        }

        var before = bucket.Fields().ToDictionary(f => f.Name, f => f.Value);
        var changed = bucket.Change(maxFileSize, allowed, isPublic, now);
        if (changed.Count == 0)
        {
            await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(Bucket.From(bucket));
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var after = bucket.Fields().Where(f => changed.Contains(f.Name)).ToList();
        await outbox.WriteAsync(connection, raw, BucketUpdated.Definition, tenant.OrganizationId, projectId, null,
            new BucketUpdated(bucket.Id, bucket.Name, bucket.MaxFileSize, bucket.AllowedMimeTypes, bucket.Public), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(BucketUpdated.Type, "bucket", bucket.Id.ToString(),
            AuditDiff.Of([.. changed.Select(field => (field, before[field]))], after), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(Bucket.From(bucket));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "bucket")] string name,
        StorageDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IJobQueue queue,
        IDryRunContext dryRun,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = StorageSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = StorageSql.Raw(db, transaction);
        var bucket = await FindAsync(db, name, tracked: false, cancellationToken, forUpdate: true).ConfigureAwait(false);
        if (bucket is null)
        {
            return NotFound(name);
        }

        long fileCount;
        await using (var delete = new NpgsqlCommand("""
            WITH gone AS (DELETE FROM storage.files WHERE bucket_id = $1 RETURNING 1)
            SELECT count(*) FROM gone
            """, connection, raw))
        {
            delete.Parameters.Add(new NpgsqlParameter { Value = bucket.Id.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            fileCount = (long)(await delete.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
        }

        await using (var delete = new NpgsqlCommand("DELETE FROM storage.buckets WHERE id = $1", connection, raw))
        {
            delete.Parameters.Add(new NpgsqlParameter { Value = bucket.Id.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var prefix = BucketPrefix.Of(projectId, bucket.Id);
        if (dryRun.Active)
        {
            dryRun.RecordFile(prefix.Path, "delete");
        }

        await queue.EnqueueAsync(connection, raw, StorageJobs.DeleteBlobs, DeleteBlobs.Bucket(projectId, bucket.Id),
            new EnqueueOptions { DedupeKey = $"storage.delete_blobs:{bucket.Id}", OrganizationId = tenant.OrganizationId, ProjectId = projectId },
            cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, raw, BucketDeleted.Definition, tenant.OrganizationId, projectId, null,
            new BucketDeleted(bucket.Id, bucket.Name, fileCount), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(BucketDeleted.Type, "bucket", bucket.Id.ToString(),
            AuditDiff.Of([.. bucket.Fields(), ("file_count", fileCount)], null), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ApiResults.NoContent();
    }

    /// <summary>The bucket by name in the open transaction's project, or <see langword="null"/>; a malformed name simply misses.</summary>
    public static async Task<BucketRecord?> FindAsync(StorageDbContext db, string name, bool tracked, CancellationToken cancellationToken,
        bool forUpdate = false, bool forShare = false)
    {
        if (!BucketRules.IsWellFormed(name) || name == BucketRules.ReservedName)
        {
            return null;
        }

        var query = forUpdate
            ? db.Buckets.FromSql($"SELECT * FROM storage.buckets WHERE name = {name} FOR UPDATE")
            : forShare
                ? db.Buckets.FromSql($"SELECT * FROM storage.buckets WHERE name = {name} FOR SHARE")
                : db.Buckets.Where(b => b.Name == name);
        if (!tracked)
        {
            query = query.AsNoTracking();
        }

        return await query.FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public static ProblemResult NotFound(string name) =>
        StorageErrors.BucketNotFound.Problem($"The project has no bucket named '{name}' that you may use.");

    private static ProblemResult NameTaken(string name) =>
        StorageErrors.BucketExists.Problem($"The project already has a bucket named '{name}'.");
}
