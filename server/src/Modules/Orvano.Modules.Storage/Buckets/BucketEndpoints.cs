using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Storage.Persistence;
using Orvano.Wire;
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

    /// <summary>Whether the bucket serves plain URLs that anyone may fetch without a credential. It changes no rule: listing, metadata and signing still follow <c>rules</c>. Default false.</summary>
    public bool? Public { get; init; }

    /// <summary>Who may read, upload, change and delete files under rules (users, guests, agents without <c>admin</c>). Left out, every list is empty and the bucket is closed to them.</summary>
    public BucketRulesChange? Rules { get; init; }
}

/// <summary>
/// Bucket rules to set (spec 0043): for each action, the principals that may do it (<c>any</c>, <c>guests</c>,
/// <c>users</c>, <c>owner</c>, <c>user:usr_…</c>, <c>label:&lt;label&gt;</c>), at most 50. A list left out or null keeps
/// its current value (empty on create); an empty list allows nobody.
/// </summary>
internal sealed record BucketRulesChange
{
    /// <summary>Who may list, get, download and sign the bucket's files.</summary>
    public IReadOnlyList<string?>? Read { get; init; }

    /// <summary>Who may upload files.</summary>
    public IReadOnlyList<string?>? Create { get; init; }

    /// <summary>Who may rename, replace or change a file; they must also be allowed to read it.</summary>
    public IReadOnlyList<string?>? Update { get; init; }

    /// <summary>Who may delete a file; they must also be allowed to read it.</summary>
    public IReadOnlyList<string?>? Delete { get; init; }
}

/// <summary>A bucket's rules: who may read, upload, change and delete its files under rules (spec 0043). Each list is normalized and may be empty, which allows nobody.</summary>
/// <param name="Read">Who may list, get, download and sign files.</param>
/// <param name="Create">Who may upload files.</param>
/// <param name="Update">Who may rename, replace or change a file.</param>
/// <param name="Delete">Who may delete a file.</param>
internal sealed record BucketRules(IReadOnlyList<string> Read, IReadOnlyList<string> Create, IReadOnlyList<string> Update, IReadOnlyList<string> Delete)
{
    public BucketRulesEvent ToEvent() => new(Read, Create, Update, Delete);
}

/// <summary>A change to a bucket. Its name never changes; fields left out stay.</summary>
internal sealed class UpdateBucketRequest
{
    /// <summary>A new size limit in bytes. Files already stored are not checked again.</summary>
    public Optional<long?> MaxFileSize { get; init; }

    /// <summary>New allowed types; an empty list takes every type. Files already stored are not checked again.</summary>
    public Optional<IReadOnlyList<string?>?> AllowedMimeTypes { get; init; }

    /// <summary>A new public flag: whether plain URLs serve the bucket's files.</summary>
    public Optional<bool?> Public { get; init; }

    /// <summary>Rule lists to change; a list left out or null keeps its value, an empty list allows nobody.</summary>
    public Optional<BucketRulesChange?> Rules { get; init; }
}

/// <summary>A storage bucket: a named place for files with a size limit and the types it takes.</summary>
/// <param name="Id">The bucket.</param>
/// <param name="Name">Its name, which is also its key in every storage path. It never changes.</param>
/// <param name="MaxFileSize">The largest file it takes, in bytes. One upload request also stops at the instance's Storage:MaxUploadSize.</param>
/// <param name="AllowedMimeTypes">The types it takes, sorted; empty takes every type.</param>
/// <param name="Public">Whether plain URLs serve its files to anyone. It changes no rule.</param>
/// <param name="Rules">Who may read, upload, change and delete its files under rules.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When its settings last changed.</param>
internal sealed record Bucket(BucketId Id, string Name, long MaxFileSize, IReadOnlyList<string> AllowedMimeTypes, bool Public, BucketRules Rules,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static Bucket From(BucketRecord bucket) =>
        new(bucket.Id, bucket.Name, bucket.MaxFileSize, bucket.AllowedMimeTypes, bucket.Public, bucket.RulesBody(), bucket.CreatedAt, bucket.UpdatedAt);
}

/// <summary>
/// The bucket endpoints (spec 0041, "API surface"): <c>/v1/storage/buckets</c>, <c>management</c>, in the project the
/// <c>Orvano-Project</c> header names. Every read and write runs in a <see cref="StorageDbContext"/> transaction, so
/// the project wall shows the project's own buckets only.
/// </summary>
internal static class BucketEndpoints
{
    private const string ListBucketsTool = """
        List the project's storage buckets, ordered by name, one page at a time (limit 1 to 200, default 50; pass the answer's next_cursor as cursor for the next page). Each bucket shows its size limit in bytes, the file types it takes (empty takes every type), its public flag (plain URLs for anyone) and its rules: who may read, create (upload), update and delete files, as principals such as users, owner, guests or label:staff. An agent token without admin acts under those rules like a guest, so a bucket whose rules name nothing it matches answers bucket_not_found to its file calls.
        """;

    private const string CreateBucketTool = """
        Create a storage bucket in the project. name: 1 to 63 characters, lowercase letters, digits, _ and -, starting with a letter or digit; not buckets; it never changes. max_file_size: the largest file in bytes (default 50 MiB). allowed_mime_types: the types it takes, such as ["image/png", "image/*"]; leave it out to take every type. rules: who may read, create, update and delete files for app users and guests, each a list of principals (any, guests, users, owner, user:usr_..., label:<label>); left out, nobody under rules may touch the files. public: true serves every file by a plain URL to anyone. An agent token without admin may not set rules or public (agent.approval_required); a person must. Files are uploaded by app code, not by this tool.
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
            .WithSummary("Create a bucket with a size limit, the file types it takes, a public flag and its rules.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, StorageErrors.BucketExists, StorageErrors.BucketLimitReached, AccessErrors.AgentApprovalRequired,
                AccessErrors.CsrfFailed)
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
            .WithSummary("Change a bucket's size limit, allowed types, public flag or rules. Its name never changes, and stored files are not checked again.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, StorageErrors.BucketNotFound, AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed);

        buckets.MapDelete("/{bucket}", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("bucket.delete")
            .WithSummary("Delete a bucket and every file in it. The bytes leave the disk shortly after.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, StorageErrors.BucketNotFound, AccessErrors.CsrfFailed);

        buckets.MapPost("/{bucket}/request_delete", RequestDeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.StorageWrite)
            .WithName("bucket.request_delete")
            .WithSummary("As an agent, ask a person to delete a bucket and every file in it. Nothing is deleted until a member approves it in the console.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, StorageErrors.BucketNotFound, PlatformErrors.AuthForbidden,
                ApprovalErrors.LimitReached, AccessErrors.CsrfFailed)
            .McpTool("delete_bucket", "Ask to delete a bucket", DeleteTool, destructive: true);
    }

    private const string DeleteTool = """
        Ask a person to delete a bucket and every file in it, for good. Nothing is deleted now: the answer is pending_approval (its id, status and expires_at), and a member approves or rejects it in the console within 24 hours. Inputs: bucket (its name) and reason (optional, at most 500 characters, shown to the person). The person sees the bucket, its file count and size; if files are added or removed before they approve, the request is voided and you ask again. Poll list_pending_approvals to see the decision. Asking twice for the same bucket answers the same approval. Try it with dry_run: true.
        """;

    private static async Task<Results<Ok<DeleteRequestAnswer>, ProblemResult>> RequestDeleteAsync(
        [FromRoute(Name = "bucket")] string name,
        DeleteApprovalRequest request,
        StorageDbContext db,
        ITenantContext tenant,
        IApprovalRequests approvals,
        HttpContext http,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Spec 0067, AC-10: the body first, for any caller, as the migration apply does.
        var (reason, reasonError) = ApprovalText.Check(request.Reason, "reason");
        if (reasonError is not null)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "reason", "invalid", reasonError));
        }

        if (tenant.Actor.Type != ActorType.Agent)
        {
            return PlatformErrors.AuthForbidden.Problem("Only an agent asks for a delete. Delete it directly.");
        }

        ApprovalRequest asked;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = StorageSql.Raw(db, transaction);
            var bucket = await FindAsync(db, name, tracked: false, cancellationToken).ConfigureAwait(false);
            if (bucket is null)
            {
                return NotFound(name);
            }

            var (files, bytes) = await BucketDeletion.CountAsync(connection, raw, bucket.Id, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            asked = BucketDeleteRequests.RequestFor(bucket, files, bytes, reason, ApprovalAgents.From(http, tenant), time.GetUtcNow());
        }

        var ticket = await approvals.RequestAsync(asked, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new DeleteRequestAnswer(new PendingApprovalBody(ticket.Id, ticket.Status, ticket.ExpiresAt)));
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
                .FromSql($"SELECT * FROM storage.buckets WHERE ({after}::text IS NULL OR name COLLATE \"C\" > {after}::text) ORDER BY name COLLATE \"C\" LIMIT {page.Limit + 1}")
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
        HttpContext http,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var errors = new List<FieldError>();
        if (BucketLimits.CheckName(request.Name) is { } nameError)
        {
            errors.Add(nameError);
        }

        var maxFileSize = request.MaxFileSize ?? settings.DefaultBucketFileSize;
        if (BucketLimits.CheckMaxFileSize(maxFileSize, settings.MaxFileSize) is { } sizeError)
        {
            errors.Add(sizeError);
        }

        string[] allowed = [];
        if (request.AllowedMimeTypes is { } types && BucketLimits.CheckAllowedMimeTypes(types, out allowed) is { } typesError)
        {
            errors.Add(typesError);
        }

        var change = request.Rules;
        var rules = PrincipalLists.Merge(PermissionRules.Empty, change?.Read, change?.Create, change?.Update, change?.Delete, "rules", errors);
        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        // Spec 0043, AC-3: an agent under rules may not open a bucket to anyone; a person (or an agent with admin) must.
        if (IsAgentUnderRules(tenant, http) && (request.Public == true || !PrincipalLists.AreEqual(rules!, PermissionRules.Empty)))
        {
            return OpeningRefused();
        }

        var projectId = StorageSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        var bucket = BucketRecord.Create(projectId, request.Name, maxFileSize, allowed, request.Public ?? false, rules!, now);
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
                new BucketCreated(bucket.Id, bucket.Name, bucket.MaxFileSize, bucket.AllowedMimeTypes, bucket.Public, bucket.RulesBody().ToEvent()), now, cancellationToken).ConfigureAwait(false);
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
        HttpContext http,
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
            else if (BucketLimits.CheckMaxFileSize(size, settings.MaxFileSize) is { } sizeError)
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
            if (BucketLimits.CheckAllowedMimeTypes(request.AllowedMimeTypes.Value ?? [], out var normalized) is { } typesError)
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

        // The lists are checked for shape before the row is read; the merge and needs_read run on the locked row below.
        var rulesChange = request.Rules.HasValue ? request.Rules.Value : null;
        if (rulesChange is not null)
        {
            PrincipalLists.Merge(PermissionRules.Empty, rulesChange.Read ?? [], rulesChange.Create ?? [], rulesChange.Update ?? [], rulesChange.Delete ?? [],
                "rules", errors);
            errors.RemoveAll(e => e.Code == "needs_read");
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        // Spec 0043, AC-3: presence alone refuses, so the answer never depends on the stored row (dry runs included).
        if (IsAgentUnderRules(tenant, http) && (request.Public.HasValue || rulesChange is not null))
        {
            return OpeningRefused();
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

        PermissionRules? rules = null;
        if (rulesChange is not null)
        {
            rules = PrincipalLists.Merge(bucket.Rules(), rulesChange.Read, rulesChange.Create, rulesChange.Update, rulesChange.Delete, "rules", errors);
            if (rules is null)
            {
                return PlatformErrors.ValidationFailed.Problem([.. errors]);
            }
        }

        var before = bucket.Fields().ToDictionary(f => f.Name, f => f.Value);
        var changed = bucket.Change(maxFileSize, allowed, isPublic, rules, now);
        if (changed.Count == 0)
        {
            await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(Bucket.From(bucket));
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var after = bucket.Fields().Where(f => changed.Contains(f.Name)).ToList();
        await outbox.WriteAsync(connection, raw, BucketUpdated.Definition, tenant.OrganizationId, projectId, null,
            new BucketUpdated(bucket.Id, bucket.Name, bucket.MaxFileSize, bucket.AllowedMimeTypes, bucket.Public, bucket.RulesBody().ToEvent()), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, raw, new AuditEntry(BucketUpdated.Type, "bucket", bucket.Id.ToString(),
            AuditDiff.Of([.. changed.Select(field => (field, before[field]))], after), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(Bucket.From(bucket));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "bucket")] string name,
        StorageDbContext db,
        BucketDeletion deletion,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = StorageSql.Raw(db, transaction);
        var bucket = await FindAsync(db, name, tracked: false, cancellationToken, forUpdate: true).ConfigureAwait(false);
        if (bucket is null)
        {
            return NotFound(name);
        }

        await deletion.DeleteAsync(connection, raw, bucket, null, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ApiResults.NoContent();
    }

    /// <summary>The bucket by name in the open transaction's project, or <see langword="null"/>; a malformed name simply misses.</summary>
    public static async Task<BucketRecord?> FindAsync(StorageDbContext db, string name, bool tracked, CancellationToken cancellationToken,
        bool forUpdate = false, bool forShare = false)
    {
        if (!BucketLimits.IsWellFormed(name) || name == BucketLimits.ReservedName)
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

    /// <summary>An agent token without <c>admin</c>: the one caller that acts under rules on these member endpoints.</summary>
    private static bool IsAgentUnderRules(ITenantContext tenant, HttpContext http) =>
        tenant.Actor.Type == ActorType.Agent && http.CallerScopesOf()?.Contains(PermissionScopes.Admin) != true;

    private static ProblemResult OpeningRefused() =>
        AccessErrors.AgentApprovalRequired.Problem(
            "Setting a bucket's rules or public flag opens its files to people, and this agent token does not hold the admin scope. A person must make this change.");

    public static ProblemResult NotFound(string name) =>
        StorageErrors.BucketNotFound.Problem($"The project has no bucket named '{name}' that you may use.");

    private static ProblemResult NameTaken(string name) =>
        StorageErrors.BucketExists.Problem($"The project already has a bucket named '{name}'.");
}
