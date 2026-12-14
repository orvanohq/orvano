using System.ComponentModel;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Builds;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Sites.Builds;
using Orvano.Modules.Sites.Files;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Api;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;
using Orvano.Wire.Sandbox;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.Deployments;

/// <summary>
/// The upload body of <c>site_deployment.create</c>: <c>multipart/form-data</c> with exactly one file part named
/// <c>archive</c>, a zip or a gzipped tar of the built site. Only the contract reads this type; the handler streams the
/// body itself.
/// </summary>
internal sealed class SiteArchiveForm
{
    /// <summary>The built site as a zip or a .tar.gz. Its first bytes decide the format, never its declared type.</summary>
    public required Stream Archive { get; init; }
}

/// <summary>The <c>/v1/sites/{site}/deployments</c> endpoints (spec 0076, AC-4, AC-5, AC-7 and AC-8).</summary>
internal static class DeploymentEndpoints
{
    public const long MultipartOverhead = 1024 * 1024;

    private const int MaxPartHeaderBytes = 16 * 1024;

    private const string Multipart = "multipart/form-data";

    private const string AnyType = "*/*";

    private const string RetryAfterSeconds = "5";

    public static void Map(RouteGroupBuilder sites, long maxUploadBody)
    {
        var deployments = sites.MapGroup("/{site}/deployments");
        deployments.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("site_deployment.create")
            .WithSummary("Upload a built site, or a Next.js site's source, as a zip or a gzipped tar in a multipart/form-data part named archive. It becomes a new deployment with its own preview address; a Next.js source is built first. With promote=true it also goes to production, a Next.js one when its build is ready.")
            .Accepts<SiteArchiveForm>(Multipart, AnyType)
            .WithStreamedBody(maxUploadBody)
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, SitesErrors.ArchiveInvalid,
                SitesErrors.ArchiveTooLarge, SitesErrors.FallbackNotFound, SitesErrors.DeploymentLimitReached, SitesErrors.UploadBusy,
                SitesErrors.StorageLimitReached, SitesErrors.BuildLimitReached, AccessErrors.CsrfFailed);

        deployments.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("site_deployment.list")
            .WithSummary("List a site's deployments, newest first.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound);

        deployments.MapGet("/{deployment}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("site_deployment.get")
            .WithSummary("Get one deployment of a site: its preview address, files, fallback and whether it is in production.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, SitesErrors.DeploymentNotFound);

        deployments.MapGet("/{deployment}/logs", BuildLogEndpoint.LogsAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("site_deployment.logs")
            .WithSummary("Read a Next.js deployment's build log lines after a sequence number; with wait, wait up to 25 seconds for new lines while it builds.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, SitesErrors.DeploymentNotFound);

        deployments.MapPost("/{deployment}/promote", PromoteAsync)
            .RequiresRole(ApiRole.Developer)
            .WithName("site_deployment.promote")
            .WithSummary("Point the site's production address at this deployment, at once. The deployment it replaces becomes the one a rollback returns to.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, SitesErrors.DeploymentNotFound,
                SitesErrors.NotReady, AccessErrors.CsrfFailed);
    }

    internal static ProblemResult DeploymentNotFound(string deployment) =>
        SitesErrors.DeploymentNotFound.Problem($"The site has no deployment '{deployment}'.");

    private static ProblemResult Busy(string detail) => SitesErrors.UploadBusy.Problem(detail).WithHeader(HeaderNames.RetryAfter, RetryAfterSeconds);

    private static async Task<Results<Created<SiteDeployment>, ProblemResult>> CreateAsync(
        [FromRoute(Name = "site")] string name,
        [Description("The file to serve for a path that matches no file and has no dot in its last segment, such as index.html for a single page app. Omit for none.")]
        [FromQuery(Name = "fallback")] string? fallback,
        [Description("true to send the new deployment to production at once; default false.")]
        [FromQuery(Name = "promote")] bool? promote,
        HttpContext context,
        SitesDbContext db,
        NpgsqlDataSource database,
        ITenantContext tenant,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IDryRunContext dryRun,
        SiteFiles files,
        SiteFileLock fileLock,
        UploadGate gate,
        SiteAddresses addresses,
        RouteCache routes,
        SitesMetrics metrics,
        IJobQueue queue,
        RuntimeImages images,
        IOptions<SitesOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var projectId = SitesSql.ProjectOf(tenant);
        if (fallback is not null && SourcePaths.Clean(fallback) != fallback)
        {
            return SitesErrors.FallbackNotFound.Problem("fallback is a path of a file in the archive, such as index.html, with no leading / and no . or .. segment.");
        }

        // Before a byte of the body: the site exists and has room for one more deployment.
        SiteRow? site;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = SitesSql.Raw(db, transaction);
            site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
            if (site is null)
            {
                return SiteEndpoints.NotFound(name);
            }

            if (await DeploymentStore.CountAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false) >= settings.Deployments.MaxPerSite)
            {
                return LimitReached(settings);
            }

            // Spec 0082, AC-2: a Next.js upload takes no fallback and needs room for one more build, both before a byte of the body.
            if (site.Framework == SiteFrameworks.NextJsName)
            {
                if (fallback is not null)
                {
                    return SourceUpload.FallbackRefused();
                }

                if (!await SourceUpload.HasRoomAsync(connection, raw, projectId, settings, cancellationToken).ConfigureAwait(false))
                {
                    return SourceUpload.LimitReached(settings);
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        using var slot = gate.TryEnter(projectId);
        if (slot is null)
        {
            return Busy("This instance is reading as many site uploads as it allows (Sites:Uploads:MaxConcurrent, MaxConcurrentPerProject); try again in a few seconds.");
        }

        if (context.Request.Headers.ContainsKey(ApiHeaders.IdempotencyKey) && context.Request.ContentLength is null)
        {
            return SitesErrors.ArchiveInvalid.Problem(
                "An upload with Idempotency-Key needs a Content-Length, since the key covers the body's length rather than its bytes.");
        }

        if (context.Request.ContentLength is { } length && length > settings.Uploads.MaxUploadBytes + MultipartOverhead)
        {
            metrics.Deployment("too_large");
            return SitesErrors.ArchiveTooLarge.Problem($"The upload is over {settings.Uploads.MaxUploadMb} MiB (Sites:Uploads:MaxUploadMb).");
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
        {
            bodyLimit.MaxRequestBodySize = settings.Uploads.MaxUploadBytes + MultipartOverhead;
        }

        await using var held = await fileLock.TryTakeAsync(site.Id, cancellationToken).ConfigureAwait(false);
        if (held is null)
        {
            return Busy($"Another upload of the site '{name}' is running; try again when it ends.");
        }

        if (site.Framework == SiteFrameworks.NextJsName)
        {
            try
            {
                return await SourceUpload.CreateAsync(context, new SourceUploadServices(db, tenant, projects, outbox, audit, dryRun, queue, files, addresses, images,
                    metrics, settings, time), site, promote ?? false, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                metrics.Deployment("failed");
                throw;
            }
        }

        // The site's stored blobs and the project's usage, read once the file lock is held: no other writer changes them now.
        HashSet<string> known;
        long storedBefore;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            known = await DeploymentStore.BlobsAsync(connection, transaction, site.Id, cancellationToken).ConfigureAwait(false);
            (storedBefore, _) = await DeploymentStore.UsageAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var archive = new SiteArchive(files, projectId, site.Id, known, storedBefore,
            new ArchiveLimits(settings.Uploads.MaxUploadBytes, settings.Uploads.MaxSiteBytes, settings.Uploads.MaxFiles, settings.Uploads.MaxStoredBytesPerProject),
            dryRun.Active);
        var committed = false;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(settings.Uploads.Timeout);
            var read = await ReadArchiveAsync(context, archive, settings, metrics, cancellationToken, deadline.Token).ConfigureAwait(false);
            if (read.Problem is { } refused)
            {
                return refused;
            }

            var result = await CommitAsync(new Upload(db, tenant, projects, outbox, audit, dryRun, files, addresses, routes, settings, time), name, archive,
                read.Files!, fallback, promote ?? false, cancellationToken).ConfigureAwait(false);
            committed = result.Result is Created<SiteDeployment> && !dryRun.Active;
            metrics.Deployment(result.Result is Created<SiteDeployment> ? "created" : "refused");
            if (committed)
            {
                metrics.UploadBytes(archive.NewBytes);
            }

            return result;
        }
        catch
        {
            metrics.Deployment("failed");
            throw;
        }
        finally
        {
            if (!committed)
            {
                archive.DeleteFresh();
            }
        }
    }

    /// <summary>Reads the one <c>archive</c> part through <see cref="SiteArchive"/>.</summary>
    internal static async Task<(IReadOnlyList<ArchiveFile>? Files, ProblemResult? Problem)> ReadArchiveAsync(HttpContext context, SiteArchive archive,
        SitesOptions settings, SitesMetrics metrics, CancellationToken requestAborted, CancellationToken deadline)
    {
        const string OnePart = "The upload is a multipart/form-data body with exactly one file part named archive.";
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var media)
            || !media.MediaType.Equals(Multipart, StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(media.Boundary).Value is not { Length: > 0 and <= 70 } boundary)
        {
            metrics.Deployment("refused");
            return (null, SitesErrors.ArchiveInvalid.Problem(OnePart));
        }

        var reader = new MultipartReader(boundary, context.Request.Body) { HeadersCountLimit = 16, HeadersLengthLimit = MaxPartHeaderBytes };
        try
        {
            var section = await reader.ReadNextSectionAsync(deadline).ConfigureAwait(false);
            if (section is null
                || !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                || !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase)
                || HeaderUtilities.RemoveQuotes(disposition.Name).Value != "archive")
            {
                metrics.Deployment("refused");
                return (null, SitesErrors.ArchiveInvalid.Problem(OnePart));
            }

            var files = await archive.ReadAsync(section.Body, deadline).ConfigureAwait(false);
            if (await reader.ReadNextSectionAsync(deadline).ConfigureAwait(false) is not null)
            {
                metrics.Deployment("refused");
                return (null, SitesErrors.ArchiveInvalid.Problem(OnePart));
            }

            return (files, null);
        }
        catch (SiteArchiveRefusedException refused)
        {
            metrics.Deployment("refused");
            return (null, SitesErrors.ArchiveInvalid.Problem($"The archive breaks a rule: {refused.Message}"));
        }
        catch (SiteArchiveTooLargeException tooLarge)
        {
            metrics.Deployment("too_large");
            return (null, SitesErrors.ArchiveTooLarge.Problem(tooLarge.Message));
        }
        catch (SiteStorageFullException full)
        {
            metrics.Deployment("refused");
            return (null, SitesErrors.StorageLimitReached.Problem(full.Message));
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            metrics.Deployment("too_large");
            return (null, SitesErrors.ArchiveTooLarge.Problem($"The upload is over {settings.Uploads.MaxUploadMb} MiB (Sites:Uploads:MaxUploadMb)."));
        }
        catch (InvalidDataException)
        {
            metrics.Deployment("refused");
            return (null, SitesErrors.ArchiveInvalid.Problem("The body is not readable multipart/form-data."));
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        {
            metrics.Deployment("refused");
            return (null, SitesErrors.ArchiveInvalid.Problem(
                $"The upload did not finish within {(int)settings.Uploads.Timeout.TotalMinutes} minutes (Sites:Uploads:Timeout)."));
        }
    }

    private sealed record Upload(SitesDbContext Db, ITenantContext Tenant, IProjectDirectory Projects, IOutboxWriter Outbox, IAuditWriter Audit,
        IDryRunContext DryRun, SiteFiles Files, SiteAddresses Addresses, RouteCache Routes, SitesOptions Settings, TimeProvider Time);

    /// <summary>The upload's one transaction (AC-4), in the module's lock order after the file lock the caller holds.</summary>
    private static async Task<Results<Created<SiteDeployment>, ProblemResult>> CommitAsync(Upload u, string name, SiteArchive archive,
        IReadOnlyList<ArchiveFile> archiveFiles, string? fallback, bool promote, CancellationToken cancellationToken)
    {
        var projectId = SitesSql.ProjectOf(u.Tenant);
        var now = u.Time.GetUtcNow();
        await using var transaction = await u.Db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(u.Db, transaction);
        if (!await u.Projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        var site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (site is null)
        {
            return SiteEndpoints.NotFound(name);
        }

        await SitesSql.LockQuotaAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        if (await DeploymentStore.CountAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false) >= u.Settings.Deployments.MaxPerSite)
        {
            return LimitReached(u.Settings);
        }

        if (fallback is not null && !archiveFiles.Any(f => f.Path == fallback))
        {
            return SitesErrors.FallbackNotFound.Problem($"The archive holds no file '{fallback}' (after its single top folder, if any, was stripped).");
        }

        var (storedBytes, fileRows) = await DeploymentStore.UsageAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        var limits = u.Settings.Uploads;
        if (storedBytes + archive.NewBytes > limits.MaxStoredBytesPerProject)
        {
            return SitesErrors.StorageLimitReached.Problem(
                $"The project's sites would hold more than {limits.MaxStoredMbPerProject} MiB (Sites:Uploads:MaxStoredMbPerProject).");
        }

        if (fileRows + archiveFiles.Count > limits.MaxFileRowsPerProject)
        {
            return SitesErrors.StorageLimitReached.Problem(
                $"The project's deployments would list more than {limits.MaxFileRowsPerProject} files (Sites:Uploads:MaxFileRowsPerProject).");
        }

        var actor = u.Tenant.Actor;
        var deployment = new DeploymentRow(SiteDeploymentId.New(), site.Id, archive.Format, archiveFiles.Count, archiveFiles.Sum(f => f.Size), fallback,
            actor.Type, actor.Id, now)
        { ProjectId = projectId };
        await DeploymentStore.InsertAsync(connection, raw, projectId, deployment, archiveFiles, archive.NewBlobs, cancellationToken).ConfigureAwait(false);
        await u.Outbox.WriteAsync(connection, raw, SiteDeploymentCreated.Definition, u.Tenant.OrganizationId, projectId, null,
            deployment.Created(site.Name),
            now, cancellationToken).ConfigureAwait(false);
        await u.Audit.WriteAsync(connection, raw, new AuditEntry(SiteDeploymentCreated.Type, "site_deployment", deployment.Id.ToString(),
            AuditDiff.Of(null, [("site", site.Name), .. deployment.Fields()]), u.Tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        if (promote)
        {
            var moved = site with { Production = deployment.Id, Previous = site.Production, UpdatedAt = now };
            await SiteEndpoints.MovePointersAsync(connection, raw, u.Outbox, u.Audit, u.Tenant.OrganizationId, site, moved, SitePointersMoved.Promoted, now, cancellationToken)
                .ConfigureAwait(false);
        }

        if (u.DryRun.Active)
        {
            u.DryRun.RecordFile(u.Files.BlobsFolder(projectId, site.Id), "create");
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (promote && !u.DryRun.Active)
        {
            u.Routes.Forget(site.Name);
        }

        return ApiResults.Created($"/v1/sites/{site.Name}/deployments/{deployment.Id}", deployment.ToWire(site.Name, u.Addresses.Base, promote));
    }

    internal static ProblemResult LimitReached(SitesOptions settings) =>
        SitesErrors.DeploymentLimitReached.Problem(
            $"The site already holds {settings.Deployments.MaxPerSite} deployments, the most this instance allows (Sites:Deployments:MaxPerSite). Delete the site to start again.");

    private static async Task<Results<Ok<Page<SiteDeployment>>, ProblemResult>> ListAsync(
        [FromRoute(Name = "site")] string name,
        PageRequest page,
        SitesDbContext db,
        ITenantContext tenant,
        SiteAddresses addresses,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? afterTime = null;
        Guid? afterId = null;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String || !keys[0].TryGetDateTimeOffset(out var at)
                || keys[1].ValueKind != JsonValueKind.String || !SiteDeploymentId.TryParse(keys[1].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            (afterTime, afterId) = (at, id.Value);
        }

        var projectId = SitesSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        var site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
        if (site is null)
        {
            return SiteEndpoints.NotFound(name);
        }

        var rows = await DeploymentStore.ListAsync(connection, raw, site.Id, afterTime, afterId, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(r => r.ToWire(site.Name, addresses.Base, r.Id == site.Production))], d => [d.CreatedAt, d.Id]));
    }

    private static async Task<Results<Ok<SiteDeployment>, ProblemResult>> GetAsync(
        [FromRoute(Name = "site")] string name,
        [FromRoute(Name = "deployment")] SiteDeploymentId id,
        SitesDbContext db,
        ITenantContext tenant,
        SiteAddresses addresses,
        CancellationToken cancellationToken)
    {
        var projectId = SitesSql.ProjectOf(tenant);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        var site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
        if (site is null)
        {
            return SiteEndpoints.NotFound(name);
        }

        if (await DeploymentStore.FindAsync(connection, raw, site.Id, id, cancellationToken).ConfigureAwait(false) is not { } row)
        {
            return DeploymentNotFound(id.ToString());
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(row.ToWire(site.Name, addresses.Base, row.Id == site.Production));
    }

    private static async Task<Results<Ok<Site>, ProblemResult>> PromoteAsync(
        [FromRoute(Name = "site")] string name,
        [FromRoute(Name = "deployment")] SiteDeploymentId id,
        SitesDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        IDryRunContext dryRun,
        SiteAddresses addresses,
        RouteCache routes,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = SitesSql.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        var site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (site is null)
        {
            return SiteEndpoints.NotFound(name);
        }

        if (await DeploymentStore.FindAsync(connection, raw, site.Id, id, cancellationToken, "FOR SHARE").ConfigureAwait(false) is not { } target)
        {
            return DeploymentNotFound(id.ToString());
        }

        if (target.Status != SiteDeploymentStates.Ready)
        {
            return SitesErrors.NotReady.Problem($"The deployment {id} is {target.Status}; only a ready deployment can go to production.",
                "Wait for its build to be ready, deploy again, or promote a ready deployment.");
        }

        if (site.Production == id)
        {
            // Already in production: nothing changes, no event and no audit row.
            await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(site.ToWire(addresses.Base));
        }

        var moved = site with { Production = id, Previous = site.Production, UpdatedAt = now };
        await SiteEndpoints.MovePointersAsync(connection, raw, outbox, audit, tenant.OrganizationId, site, moved, SitePointersMoved.Promoted, now, cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            routes.Forget(site.Name);
        }

        return TypedResults.Ok(moved.ToWire(addresses.Base));
    }
}
