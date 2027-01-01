using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.IO.Compression;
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
using Orvano.Infrastructure.Archives;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Builds;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Executor;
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

/// <summary>Files to deploy to a site without an archive (spec 0090, AC-16).</summary>
internal sealed class DeploySiteRequest
{
    /// <summary>1 to 1000 files: a static site's built output, or a Next.js app's source folder.</summary>
    [Required]
    public IReadOnlyList<DeploySiteFile>? Files { get; init; }

    /// <summary>A static site's file to serve for a path that matches no file and has no dot in its last segment, such as index.html for a single page app. Omit for none; a Next.js site takes none.</summary>
    public string? Fallback { get; init; }

    /// <summary>true to send the new deployment to production at once (a Next.js one when its build is ready); default false.</summary>
    public bool? Promote { get; init; }
}

/// <summary>One file of a deploy from inline files.</summary>
internal sealed class DeploySiteFile
{
    /// <summary>Its path, as an archive entry, such as index.html or assets/app.js: no leading /, no .. or . segment, no backslash, at most 1024 bytes. A single folder holding every file is stripped, as in an archive.</summary>
    [Required]
    public string? Path { get; init; }

    /// <summary>Its content: text when encoding is utf8, else base64. It may be empty, as a static site's .nojekyll is.</summary>
    [Required(AllowEmptyStrings = true)]
    public string? Content { get; init; }

    /// <summary>utf8 (the default) or base64.</summary>
    public string? Encoding { get; init; }
}

/// <summary>Where an upload's archive comes from: the multipart body of <c>site_deployment.create</c>, or the files of <c>site.deploy</c>.</summary>
internal abstract class ArchiveInput
{
    /// <summary>Checks and readies the input once the site, its limits and an upload slot are known, before the file lock.</summary>
    public abstract Task<ProblemResult?> PrepareAsync(SitesOptions settings, SitesMetrics metrics, CancellationToken cancellationToken);
}

/// <summary>The streamed <c>multipart/form-data</c> body of <c>site_deployment.create</c>.</summary>
internal sealed class MultipartInput(HttpContext context) : ArchiveInput
{
    public HttpContext Context => context;

    public override Task<ProblemResult?> PrepareAsync(SitesOptions settings, SitesMetrics metrics, CancellationToken cancellationToken)
    {
        if (context.Request.Headers.ContainsKey(ApiHeaders.IdempotencyKey) && context.Request.ContentLength is null)
        {
            return Task.FromResult<ProblemResult?>(SitesErrors.ArchiveInvalid.Problem(
                "An upload with Idempotency-Key needs a Content-Length, since the key covers the body's length rather than its bytes."));
        }

        if (context.Request.ContentLength is { } length && length > settings.Uploads.MaxUploadBytes + DeploymentEndpoints.MultipartOverhead)
        {
            metrics.Deployment("too_large");
            return Task.FromResult<ProblemResult?>(SitesErrors.ArchiveTooLarge.Problem($"The upload is over {settings.Uploads.MaxUploadMb} MiB (Sites:Uploads:MaxUploadMb)."));
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
        {
            bodyLimit.MaxRequestBodySize = settings.Uploads.MaxUploadBytes + DeploymentEndpoints.MultipartOverhead;
        }

        return Task.FromResult<ProblemResult?>(null);
    }
}

/// <summary>
/// The files of <c>site.deploy</c> (spec 0090, AC-16): decoded and written by the shared <see cref="InlineFiles"/> as a
/// gzipped tar in memory, never a file, which <see cref="SiteArchive"/> then reads as it reads an upload.
/// </summary>
internal sealed class InlineInput(IReadOnlyList<DeploySiteFile> files) : ArchiveInput, IDisposable
{
    private readonly MemoryStream _archive = new();

    public Stream Archive => _archive;

    public override async Task<ProblemResult?> PrepareAsync(SitesOptions settings, SitesMetrics metrics, CancellationToken cancellationToken)
    {
        try
        {
            var decoded = new List<InlineFile>(files.Count);
            for (var i = 0; i < files.Count; i++)
            {
                var file = files[i];
                decoded.Add(InlineFiles.Decode(i, file?.Path, file?.Content, file?.Encoding, executable: false));
            }

            await using (var gzip = new GZipStream(_archive, CompressionLevel.Fastest, leaveOpen: true))
            {
                await InlineFiles.WriteTarAsync(decoded, gzip, Math.Max(settings.Uploads.MaxFiles, settings.Builds.MaxSourceEntries), cancellationToken)
                    .ConfigureAwait(false);
            }

            _archive.Position = 0;
            return null;
        }
        catch (InlineFileRefusedException refused)
        {
            metrics.Deployment("refused");
            return SitesErrors.ArchiveInvalid.Problem($"The files break a rule: {refused.Message}.");
        }
    }

    public void Dispose() => _archive.Dispose();
}

/// <summary>What the upload core needs besides the request.</summary>
internal sealed record UploadServices(SitesDbContext Db, NpgsqlDataSource Database, ITenantContext Tenant, IProjectDirectory Projects, IOutboxWriter Outbox,
    IAuditWriter Audit, IDryRunContext DryRun, SiteFiles Files, SiteFileLock FileLock, UploadGate Gate, SiteAddresses Addresses, RouteCache Routes,
    SitesMetrics Metrics, IJobQueue Queue, RuntimeImages Images, SitesOptions Settings, TimeProvider Time);

/// <summary>The <c>/v1/sites/{site}/deployments</c> endpoints (spec 0076, AC-4, AC-5, AC-7 and AC-8) and <c>site.deploy</c> (spec 0090, AC-16).</summary>
internal static class DeploymentEndpoints
{
    public const long MultipartOverhead = 1024 * 1024;

    private const int MaxPartHeaderBytes = 16 * 1024;

    private const string Multipart = "multipart/form-data";

    private const string AnyType = "*/*";

    private const string RetryAfterSeconds = "5";

    private const string DeployTool = """
        Deploy files to a site, with no archive: files is 1 to 1000 items of path (as in an archive, such as index.html or assets/app.js; a single folder holding every file is stripped) and content (text, or base64 with encoding base64). The JSON body is at most 5 MiB (Sites:Uploads:MaxInlineMb), and a call through MCP is also capped by the MCP request limit (1 MiB by default, request.too_large), so for a larger site run orvano sites deploy <folder> --site <site> with this agent token instead. A static site takes its built output (index.html at the top) and an optional fallback (index.html for a single page app); a nextjs site takes the app's source with output: 'standalone', and needs the admin scope since its code runs with the project's secrets (else agent.approval_required). Each deploy is a new deployment with its own preview address (url); promote true also serves it in production (a nextjs one when its build is ready). A static deployment is ready at once; a nextjs one is queued: follow it with get_deployment_status until status is ready or failed, and get_site_build_logs to read a failed build. Try it first with dry_run: true.
        """;

    private const string ListTool = """
        List a site's deployments, newest first, one page at a time (limit 1 to 200, default 50; pass next_cursor as cursor). Each shows its ID (sdp_...), status (ready, queued, building, failed or expired), production (whether the site serves it now), kind (static or nextjs), source (upload or github), url (its own preview address), created_by and created_at. Promote one with promote_site_deployment.
        """;

    private const string StatusTool = """
        Get one deployment of a site by ID (sdp_...): status (ready, queued, building, failed or expired), failure (reason and exit_code when a build failed), production (whether the site's production address serves it), promote_on_ready, url (its own preview address), log_lines and created_at. Poll it every few seconds while status is queued or building; read get_site_build_logs when it failed. A ready deployment can go to production with promote_site_deployment.
        """;

    private const string LogsTool = """
        Read a nextjs deployment's build log after a sequence number: after (0 to start, then next_after from the last answer), limit (1 to 1000, default 500) and wait (0 to 25 seconds to wait for new lines while it builds). Each line has seq, stream and text; done is true once the build ended, and truncated when the log reached its cap. A static deployment has no build log.
        """;

    private const string PromoteTool = """
        Point a site's production address at one of its ready deployments, at once (the deployment ID from list_site_deployments or deploy_site). The deployment it replaces becomes the one rollback_site returns to. On a nextjs site this needs the admin scope, since its code runs with the project's secrets (else agent.approval_required). A deployment that is not ready answers site_deployment.not_ready. Answers the site with its new pointers.
        """;

    public static void Map(RouteGroupBuilder sites, long maxUploadBody, long maxInlineBody)
    {
        sites.MapPost("/{site}/deploy", DeployAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.SitesWrite)
            .WithName("site.deploy")
            .WithSummary("Deploy files given inline, with no archive, as one new deployment, exactly as an upload of the same files would: a static site's built output, or a Next.js site's source, which is built first. With promote=true it also goes to production, a Next.js one when its build is ready.")
            .WithJsonBodyLimit(maxInlineBody, SitesErrors.ArchiveTooLarge)
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, SitesErrors.ArchiveInvalid,
                SitesErrors.ArchiveTooLarge, SitesErrors.FallbackNotFound, SitesErrors.DeploymentLimitReached, SitesErrors.UploadBusy,
                SitesErrors.StorageLimitReached, SitesErrors.BuildLimitReached, AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed)
            .McpTool("deploy_site", "Deploy a site from files", DeployTool);

        var deployments = sites.MapGroup("/{site}/deployments");
        deployments.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.SitesWrite)
            .WithName("site_deployment.create")
            .WithSummary("Upload a built site, or a Next.js site's source, as a zip or a gzipped tar in a multipart/form-data part named archive. It becomes a new deployment with its own preview address; a Next.js source is built first. With promote=true it also goes to production, a Next.js one when its build is ready.")
            .Accepts<SiteArchiveForm>(Multipart, AnyType)
            .WithStreamedBody(maxUploadBody)
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, SitesErrors.ArchiveInvalid,
                SitesErrors.ArchiveTooLarge, SitesErrors.FallbackNotFound, SitesErrors.DeploymentLimitReached, SitesErrors.UploadBusy,
                SitesErrors.StorageLimitReached, SitesErrors.BuildLimitReached, AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed);

        deployments.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.SitesRead)
            .WithName("site_deployment.list")
            .WithSummary("List a site's deployments, newest first.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound)
            .McpTool("list_site_deployments", "List a site's deployments", ListTool);

        deployments.MapGet("/{deployment}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.SitesRead)
            .WithName("site_deployment.get")
            .WithSummary("Get one deployment of a site: its preview address, files, fallback and whether it is in production.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, SitesErrors.DeploymentNotFound)
            .McpTool("get_deployment_status", "Get a site deployment's status", StatusTool);

        deployments.MapGet("/{deployment}/logs", BuildLogEndpoint.LogsAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.SitesRead)
            .WithName("site_deployment.logs")
            .WithSummary("Read a Next.js deployment's build log lines after a sequence number; with wait, wait up to 25 seconds for new lines while it builds.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, SitesErrors.DeploymentNotFound)
            .McpTool("get_site_build_logs", "Read a site build log", LogsTool);

        deployments.MapPost("/{deployment}/promote", PromoteAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.SitesWrite)
            .WithName("site_deployment.promote")
            .WithSummary("Point the site's production address at this deployment, at once. The deployment it replaces becomes the one a rollback returns to.")
            .WithErrors(ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound, SitesErrors.SiteNotFound, SitesErrors.DeploymentNotFound,
                SitesErrors.NotReady, AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed)
            .McpTool("promote_site_deployment", "Promote a site deployment", PromoteTool);
    }

    internal static ProblemResult DeploymentNotFound(string deployment) =>
        SitesErrors.DeploymentNotFound.Problem($"The site has no deployment '{deployment}'.");

    private static ProblemResult Busy(string detail) => SitesErrors.UploadBusy.Problem(detail).WithHeader(HeaderNames.RetryAfter, RetryAfterSeconds);

    private static Task<Results<Created<SiteDeployment>, ProblemResult>> CreateAsync(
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
        CancellationToken cancellationToken) =>
        UploadAsync(new MultipartInput(context), context, new UploadServices(db, database, tenant, projects, outbox, audit, dryRun, files, fileLock, gate,
            addresses, routes, metrics, queue, images, options.Value, time), name, fallback, promote ?? false, cancellationToken);

    private static async Task<Results<Created<SiteDeployment>, ProblemResult>> DeployAsync(
        [FromRoute(Name = "site")] string name,
        DeploySiteRequest request,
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
        if (request.Files is not { Count: >= 1 and <= InlineFiles.MaxFiles } list)
        {
            return SitesErrors.ArchiveInvalid.Problem($"files holds 1 to {InlineFiles.MaxFiles} files.");
        }

        using var input = new InlineInput(list);
        return await UploadAsync(input, context, new UploadServices(db, database, tenant, projects, outbox, audit, dryRun, files, fileLock, gate, addresses,
            routes, metrics, queue, images, options.Value, time), name, request.Fallback, request.Promote ?? false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The one upload core (spec 0076, AC-4; spec 0082, AC-2; spec 0090, AC-16): the site and its limits before a byte of
    /// the archive, an upload slot, the file lock, then <see cref="SiteArchive"/> and the upload's transaction, whichever
    /// operation brought the archive.
    /// </summary>
    private static async Task<Results<Created<SiteDeployment>, ProblemResult>> UploadAsync(ArchiveInput input, HttpContext context, UploadServices s,
        string name, string? fallback, bool promote, CancellationToken cancellationToken)
    {
        var settings = s.Settings;
        var projectId = SitesSql.ProjectOf(s.Tenant);
        if (fallback is not null && SourcePaths.Clean(fallback) != fallback)
        {
            return SitesErrors.FallbackNotFound.Problem("fallback is a path of a file in the archive, such as index.html, with no leading / and no . or .. segment.");
        }

        // Before a byte of the body: the site exists and has room for one more deployment.
        SiteRow? site;
        await using (var transaction = await s.Db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = SitesSql.Raw(s.Db, transaction);
            site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
            if (site is null)
            {
                return SiteEndpoints.NotFound(name);
            }

            // Spec 0090, AC-15: a Next.js site's code runs with the project's secrets.
            if (SiteAgents.NextJsChangeRefused(s.Tenant, context, site.Framework, "Deploying to a Next.js site") is { } refused)
            {
                return refused;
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
                    return SourceUpload.FallbackRefused(input is InlineInput ? "body" : "query");
                }

                if (!await SourceUpload.HasRoomAsync(connection, raw, projectId, settings, cancellationToken).ConfigureAwait(false))
                {
                    return SourceUpload.LimitReached(settings);
                }
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        using var slot = s.Gate.TryEnter(projectId);
        if (slot is null)
        {
            return Busy("This instance is reading as many site uploads as it allows (Sites:Uploads:MaxConcurrent, MaxConcurrentPerProject); try again in a few seconds.");
        }

        if (await input.PrepareAsync(settings, s.Metrics, cancellationToken).ConfigureAwait(false) is { } unprepared)
        {
            return unprepared;
        }

        await using var held = await s.FileLock.TryTakeAsync(site.Id, cancellationToken).ConfigureAwait(false);
        if (held is null)
        {
            return Busy($"Another upload of the site '{name}' is running; try again when it ends.");
        }

        if (site.Framework == SiteFrameworks.NextJsName)
        {
            try
            {
                return await SourceUpload.CreateAsync(input, new SourceUploadServices(s.Db, s.Tenant, s.Projects, s.Outbox, s.Audit, s.DryRun, s.Queue, s.Files,
                    s.Addresses, s.Images, s.Metrics, settings, s.Time), site, promote, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                s.Metrics.Deployment("failed");
                throw;
            }
        }

        // The site's stored blobs and the project's usage, read once the file lock is held: no other writer changes them now.
        HashSet<string> known;
        long storedBefore;
        await using (var connection = await s.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            known = await DeploymentStore.BlobsAsync(connection, transaction, site.Id, cancellationToken).ConfigureAwait(false);
            (storedBefore, _) = await DeploymentStore.UsageAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var archive = new SiteArchive(s.Files, projectId, site.Id, known, storedBefore,
            new ArchiveLimits(settings.Uploads.MaxUploadBytes, settings.Uploads.MaxSiteBytes, settings.Uploads.MaxFiles, settings.Uploads.MaxStoredBytesPerProject),
            s.DryRun.Active);
        var committed = false;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(settings.Uploads.Timeout);
            var read = await ReadArchiveAsync(input, archive, settings, s.Metrics, cancellationToken, deadline.Token).ConfigureAwait(false);
            if (read.Problem is { } refused)
            {
                return refused;
            }

            var result = await CommitAsync(new Upload(s.Db, s.Tenant, s.Projects, s.Outbox, s.Audit, s.DryRun, s.Files, s.Addresses, s.Routes, settings, s.Time, context),
                site, archive, read.Files!, fallback, promote, cancellationToken).ConfigureAwait(false);
            committed = result.Result is Created<SiteDeployment> && !s.DryRun.Active;
            s.Metrics.Deployment(result.Result is Created<SiteDeployment> ? "created" : "refused");
            if (committed)
            {
                s.Metrics.UploadBytes(archive.NewBytes);
            }

            return result;
        }
        catch
        {
            s.Metrics.Deployment("failed");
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
    internal static async Task<(IReadOnlyList<ArchiveFile>? Files, ProblemResult? Problem)> ReadArchiveAsync(ArchiveInput input, SiteArchive archive,
        SitesOptions settings, SitesMetrics metrics, CancellationToken requestAborted, CancellationToken deadline)
    {
        if (input is InlineInput inline)
        {
            return await ReadCheckedAsync(() => archive.ReadAsync(inline.Archive, deadline), settings, metrics, requestAborted, deadline).ConfigureAwait(false);
        }

        var context = ((MultipartInput)input).Context;
        const string OnePart = "The upload is a multipart/form-data body with exactly one file part named archive.";
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var media)
            || !media.MediaType.Equals(Multipart, StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(media.Boundary).Value is not { Length: > 0 and <= 70 } boundary)
        {
            metrics.Deployment("refused");
            return (null, SitesErrors.ArchiveInvalid.Problem(OnePart));
        }

        var reader = new MultipartReader(boundary, context.Request.Body) { HeadersCountLimit = 16, HeadersLengthLimit = MaxPartHeaderBytes };
        ProblemResult? shape = null;
        var read = await ReadCheckedAsync(async () =>
        {
            var section = await reader.ReadNextSectionAsync(deadline).ConfigureAwait(false);
            if (section is null
                || !ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                || !disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase)
                || HeaderUtilities.RemoveQuotes(disposition.Name).Value != "archive")
            {
                shape = SitesErrors.ArchiveInvalid.Problem(OnePart);
                return [];
            }

            var files = await archive.ReadAsync(section.Body, deadline).ConfigureAwait(false);
            if (await reader.ReadNextSectionAsync(deadline).ConfigureAwait(false) is not null)
            {
                shape = SitesErrors.ArchiveInvalid.Problem(OnePart);
            }

            return files;
        }, settings, metrics, requestAborted, deadline).ConfigureAwait(false);
        if (shape is not null)
        {
            metrics.Deployment("refused");
            return (null, shape);
        }

        return read;
    }

    /// <summary>Runs one archive read and turns each refusal into its problem, for both inputs.</summary>
    private static async Task<(IReadOnlyList<ArchiveFile>? Files, ProblemResult? Problem)> ReadCheckedAsync(Func<Task<IReadOnlyList<ArchiveFile>>> read,
        SitesOptions settings, SitesMetrics metrics, CancellationToken requestAborted, CancellationToken deadline)
    {
        try
        {
            return (await read().ConfigureAwait(false), null);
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
        IDryRunContext DryRun, SiteFiles Files, SiteAddresses Addresses, RouteCache Routes, SitesOptions Settings, TimeProvider Time, HttpContext Http);

    /// <summary>
    /// The upload's one transaction (AC-4), in the module's lock order after the file lock the caller holds. It finds
    /// <paramref name="found"/>, the site whose lock and folder the upload used, by ID: a new site may have its name by now.
    /// </summary>
    private static async Task<Results<Created<SiteDeployment>, ProblemResult>> CommitAsync(Upload u, SiteRow found, SiteArchive archive,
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

        var site = await SiteStore.FindByIdAsync(connection, raw, projectId, found.Id, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (site is null)
        {
            return SiteEndpoints.NotFound(found.Name);
        }

        // Spec 0090, AC-15, again on the locked row: the framework may have changed while the archive was read.
        if (SiteAgents.NextJsChangeRefused(u.Tenant, u.Http, site.Framework, "Deploying to a Next.js site") is { } refused)
        {
            return refused;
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

        try
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!CommitFailure.ProvesRollback(exception))
        {
            archive.KeepFresh();
            throw;
        }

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
        HttpContext http,
        SitesDbContext db,
        ITenantContext tenant,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        IDryRunContext dryRun,
        IExecutorClient executor,
        IJobQueue queue,
        SiteAddresses addresses,
        RouteCache routes,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = SitesSql.ProjectOf(tenant);

        // Spec 0092, AC-18: asked before the transaction.
        var gone = await SiteImageRebuilds.FindGoneAsync(db, executor, projectId, name, _ => id, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        var site = await SiteStore.FindAsync(connection, raw, projectId, name, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (site is null)
        {
            return SiteEndpoints.NotFound(name);
        }

        if (SiteAgents.NextJsChangeRefused(tenant, http, site.Framework, "Promoting a Next.js site's deployment") is { } refused)
        {
            return refused;
        }

        if (await DeploymentStore.FindAsync(connection, raw, site.Id, id, cancellationToken, "FOR SHARE").ConfigureAwait(false) is not { } target)
        {
            return DeploymentNotFound(id.ToString());
        }

        // The deployment keeps the kind it was made with, whatever the site's framework is now (spec 0090, AC-15).
        if (SiteAgents.NextJsChangeRefused(tenant, http, target.Kind, "Promoting a Next.js deployment") is { } kindRefused)
        {
            return kindRefused;
        }

        if (target.Status != SiteDeploymentStates.Ready)
        {
            return SitesErrors.NotReady.Problem($"The deployment {id} is {target.Status}; only a ready deployment can go to production.",
                "Wait for its build to be ready, deploy again, or promote a ready deployment.");
        }

        if (site.Production == id)
        {
            // Already in production: nothing changes, no event and no audit row. Only an image that is gone is built again.
            if (gone is { } lost)
            {
                await SiteImageRebuilds.QueueAsync(connection, raw, queue, tenant.OrganizationId, projectId, lost, now, cancellationToken).ConfigureAwait(false);
            }

            await idempotency.MarkCommittedAsync(connection, raw, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(site.ToWire(addresses.Base, SiteAgents.IsAgent(tenant)));
        }

        var moved = site with { Production = id, Previous = site.Production, UpdatedAt = now };
        await SiteEndpoints.MovePointersAsync(connection, raw, outbox, audit, tenant.OrganizationId, site, moved, SitePointersMoved.Promoted, now, cancellationToken)
            .ConfigureAwait(false);
        if (gone == moved.Production && gone is { } rebuild)
        {
            await SiteImageRebuilds.QueueAsync(connection, raw, queue, tenant.OrganizationId, projectId, rebuild, now, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            routes.Forget(site.Name);
        }

        return TypedResults.Ok(moved.ToWire(addresses.Base, SiteAgents.IsAgent(tenant)));
    }
}
