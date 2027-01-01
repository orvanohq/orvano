using Microsoft.AspNetCore.Http.HttpResults;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Builds;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Sites.Files;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Errors;
using Orvano.Wire.Ids;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.Deployments;

/// <summary>What a source upload needs besides the request.</summary>
internal sealed record SourceUploadServices(SitesDbContext Db, ITenantContext Tenant, IProjectDirectory Projects, IOutboxWriter Outbox, IAuditWriter Audit,
    IDryRunContext DryRun, IJobQueue Queue, SiteFiles Files, SiteAddresses Addresses, RuntimeImages Images, SitesMetrics Metrics, SitesOptions Settings,
    TimeProvider Time);

/// <summary>
/// The <c>nextjs</c> branch of <c>site_deployment.create</c> (spec 0082, AC-2): the archive passes <see cref="SiteArchive"/>
/// in source mode into one plain tar under <c>sources/</c>, and the deployment is inserted <c>queued</c> with its
/// <c>sites.run_build</c> job. The caller holds the site's file lock and an upload slot.
/// </summary>
internal static class SourceUpload
{
    /// <summary>A <c>nextjs</c> upload takes no fallback.</summary>
    public static ProblemResult FallbackRefused(string location) =>
        PlatformErrors.ValidationFailed.Problem(new FieldError(location, "fallback", "not_allowed", "fallback applies to static deployments only; a Next.js app routes itself."));

    public static ProblemResult LimitReached(SitesOptions settings) =>
        SitesErrors.BuildLimitReached.Problem(
            $"The project already has {settings.Builds.MaxActivePerProject} Next.js builds queued or running, the most this instance allows (Sites:Builds:MaxActivePerProject).");

    /// <summary>Whether the project has room for one more active build, counted under its builds lock in the caller's transaction.</summary>
    public static async Task<bool> HasRoomAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction raw, ProjectId projectId, SitesOptions settings,
        CancellationToken cancellationToken)
    {
        await SitesSql.LockBuildsAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        return await DeploymentStore.CountActiveAsync(connection, raw, projectId, buildingOnly: false, cancellationToken).ConfigureAwait(false)
            < settings.Builds.MaxActivePerProject;
    }

    public static async Task<Results<Created<SiteDeployment>, ProblemResult>> CreateAsync(ArchiveInput input, SourceUploadServices s, SiteRow site,
        bool promote, CancellationToken cancellationToken)
    {
        var settings = s.Settings;
        var projectId = site.ProjectId;
        await using var tar = new SourceTar(s.Files);
        var archive = new SiteArchive(s.Files, projectId, site.Id, new HashSet<string>(), 0,
            new ArchiveLimits(settings.Uploads.MaxUploadBytes, settings.Builds.MaxSourceBytes, settings.Builds.MaxSourceEntries, long.MaxValue,
                "Sites:Builds:MaxSourceMb", "Sites:Builds:MaxSourceEntries"),
            s.DryRun.Active, tar);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(settings.Uploads.Timeout);
        var read = await DeploymentEndpoints.ReadArchiveAsync(input, archive, settings, s.Metrics, cancellationToken, deadline.Token).ConfigureAwait(false);
        if (read.Problem is { } refused)
        {
            return refused;
        }

        try
        {
            await tar.FinishAsync(archive.Strip, cancellationToken).ConfigureAwait(false);
        }
        catch (SiteArchiveTooLargeException tooLarge)
        {
            s.Metrics.Deployment("too_large");
            return SitesErrors.ArchiveTooLarge.Problem(tooLarge.Message);
        }

        var now = s.Time.GetUtcNow();
        await using var transaction = await s.Db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(s.Db, transaction);
        if (!await s.Projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        var locked = await SiteStore.FindByIdAsync(connection, raw, projectId, site.Id, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
        if (locked is null)
        {
            return SiteEndpoints.NotFound(site.Name);
        }

        if (!await HasRoomAsync(connection, raw, projectId, settings, cancellationToken).ConfigureAwait(false))
        {
            s.Metrics.Deployment("refused");
            return LimitReached(settings);
        }

        if (await DeploymentStore.CountAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false) >= settings.Deployments.MaxPerSite)
        {
            s.Metrics.Deployment("refused");
            return DeploymentEndpoints.LimitReached(settings);
        }

        var actor = s.Tenant.Actor;
        var deployment = new DeploymentRow(SiteDeploymentId.New(), site.Id, archive.Format, 0, tar.Size, null, actor.Type, actor.Id, now)
        {
            ProjectId = projectId,
            Kind = SiteFrameworks.NextJsName,
            Status = SiteDeploymentStates.Queued,
            BaseImage = s.Images.Reference(SiteFrameworks.NextJs.Runtime!),
            SourceSha256 = tar.Sha256,
            PromoteOnReady = promote,
        };
        await DeploymentStore.InsertAsync(connection, raw, projectId, deployment, [], [], cancellationToken).ConfigureAwait(false);
        await s.Queue.EnqueueAsync(connection, raw, SitesJobs.RunBuild, new RunSiteBuild(projectId, deployment.Id),
            new EnqueueOptions { DedupeKey = $"sites.run_build:{deployment.Id}", OrganizationId = s.Tenant.OrganizationId, ProjectId = projectId },
            cancellationToken).ConfigureAwait(false);
        await s.Outbox.WriteAsync(connection, raw, Wire.Events.SiteDeploymentCreated.Definition, s.Tenant.OrganizationId, projectId, null,
            deployment.Created(site.Name), now, cancellationToken).ConfigureAwait(false);
        await s.Audit.WriteAsync(connection, raw, new AuditEntry(Wire.Events.SiteDeploymentCreated.Type, "site_deployment", deployment.Id.ToString(),
            AuditDiff.Of(null, [("site", site.Name), .. deployment.Fields()]), s.Tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        var sourcePath = s.Files.SourcePath(projectId, site.Id, deployment.Id);
        if (s.DryRun.Active)
        {
            s.DryRun.RecordFile(sourcePath, "create");
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            tar.Place(projectId, site.Id, deployment.Id);
            try
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (CommitFailure.ProvesRollback(exception))
            {
                // Any other failed commit may have gone through: the source stays, and the sweep removes it if no deployment names it.
                s.Files.DeleteSource(projectId, site.Id, deployment.Id);
                throw;
            }
        }

        s.Metrics.Deployment("created");
        return ApiResults.Created($"/v1/sites/{site.Name}/deployments/{deployment.Id}", deployment.ToWire(site.Name, s.Addresses.Base, false));
    }
}
