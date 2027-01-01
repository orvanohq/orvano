using System.Globalization;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Sites.Domains;
using Orvano.Modules.Sites.Files;
using Orvano.Modules.Sites.GitHub;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Wire.Api;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Sites.Sites;

/// <summary>What a site delete changed, for the steps after its commit.</summary>
internal sealed record SiteDeleteResult(string Name, int DomainsDetached);

/// <summary>
/// The one site delete (spec 0076, 0082, 0083; spec 0090, AC-17): <c>site.delete</c> and an approved <c>site_delete</c>
/// both run it on a site row they locked, in their open transaction, as the request's caller.
/// </summary>
internal sealed class SiteDeletion(
    ITenantContext tenant,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IJobQueue queue,
    IDryRunContext dryRun,
    SiteFiles files,
    RouteCache routes,
    DomainDetach detach,
    TimeProvider time)
{
    /// <summary>
    /// Detaches the site's domains (each with its event), deletes the site with its deployments, queues its files' and
    /// images' removal and writes <c>site.deleted</c> with its audit row; with <paramref name="approvalId"/> the event and
    /// the diff name the approval. The caller commits, then calls <see cref="AfterCommitAsync"/>.
    /// </summary>
    public async Task<SiteDeleteResult> DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteRow site, ApprovalId? approvalId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(site);
        var projectId = SitesSql.ProjectOf(tenant);
        var now = time.GetUtcNow();

        // Spec 0083, AC-12: the site's domains are detached first, each with its event, by the deleting caller.
        var domains = await DomainStore.OfSiteAsync(connection, transaction, projectId, site.Id, cancellationToken).ConfigureAwait(false);
        await detach.DetachAsync(connection, transaction, domains, tenant.OrganizationId, cancellationToken).ConfigureAwait(false);

        long deployments;
        await using (var count = SitesSql.Command("SELECT count(*) FROM sites.deployments WHERE site_id = $1", connection, transaction, SitesSql.Uuid(site.Id.Value)))
        {
            deployments = (long)(await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
        }

        // Spec 0082, AC-6: every image of the site's Next.js deployments goes, 30 seconds later so a build that lost the race goes too.
        var images = new List<SiteDeploymentId>();
        await using (var built = SitesSql.Command("SELECT id FROM sites.deployments WHERE site_id = $1 AND kind = 'nextjs' ORDER BY created_at, id", connection, transaction,
            SitesSql.Uuid(site.Id.Value)))
        await using (var reader = await built.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                images.Add(SiteDeploymentId.From(reader.GetGuid(0)));
            }
        }

        await using (var delete = SitesSql.Command("DELETE FROM sites.sites WHERE id = $1", connection, transaction, SitesSql.Uuid(site.Id.Value)))
        {
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        if (images.Count > 0)
        {
            await queue.EnqueueAsync(connection, transaction, SitesJobs.DeleteImages, new DeleteSiteImages(projectId, images),
                new EnqueueOptions { OrganizationId = tenant.OrganizationId, ProjectId = projectId, RunAt = now + SitesJobs.ImageRemovalDelay },
                cancellationToken).ConfigureAwait(false);
        }

        await queue.EnqueueAsync(connection, transaction, SitesJobs.DeleteFiles, new DeleteSiteFiles(projectId, site.Id),
            new EnqueueOptions { DedupeKey = $"sites.delete_files:{site.Id}", OrganizationId = tenant.OrganizationId, ProjectId = projectId },
            cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, SiteDeleted.Definition, tenant.OrganizationId, projectId, null,
            new SiteDeleted(site.Id, site.Name, deployments, approvalId), now, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<(string Name, object? Value)> before = [.. site.Fields(), .. site.Pointers(), ("deployments", deployments)];
        if (approvalId is { } approval)
        {
            before = [.. before, ("approval_id", approval.ToString())];
        }

        await audit.WriteAsync(connection, transaction, new AuditEntry(SiteDeleted.Type, "site", site.Id.ToString(), AuditDiff.Of(before, null),
            tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        if (dryRun.Active)
        {
            dryRun.RecordFile(files.SiteFolder(projectId, site.Id), "delete");
        }

        return new SiteDeleteResult(site.Name, domains.Count);
    }

    /// <summary>After the commit: forgets the site's route and refreshes the domain host set; nothing in a dry run.</summary>
    public async Task AfterCommitAsync(SiteDeleteResult result, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (dryRun.Active)
        {
            return;
        }

        routes.Forget(result.Name);
        if (result.DomainsDetached > 0)
        {
            await detach.AfterCommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>What a person is shown and the digest covers (spec 0090, AC-17): the domains pointed at the site and its GitHub link.</summary>
    public sealed record Parts(IReadOnlyList<DomainId> Domains, long? RepositoryId);

    /// <summary>The domains whose target is the site, sorted by ID, and its GitHub link's repository, in the open transaction.</summary>
    public static async Task<Parts> PartsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId, CancellationToken cancellationToken,
        string lockClause = "")
    {
        var domains = new List<DomainId>();
        await using (var read = SitesSql.Command($"SELECT id FROM sites.domains WHERE site_id = $1 ORDER BY id {lockClause}", connection, transaction,
            SitesSql.Uuid(siteId.Value)))
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                domains.Add(DomainId.From(reader.GetGuid(0)));
            }
        }

        var link = await SiteGitHubLinkStore.FindAsync(connection, transaction, siteId, cancellationToken).ConfigureAwait(false);
        return new Parts(domains, link?.RepositoryId);
    }

    /// <summary>The digest of a site as a person is shown it (AC-17).</summary>
    public static byte[] Digest(SiteRow site, Parts parts)
    {
        ArgumentNullException.ThrowIfNull(site);
        ArgumentNullException.ThrowIfNull(parts);
        return ApprovalDigests.OfDelete(ApprovalKinds.SiteDelete, site.Id.ToString(), site.Name, site.Production?.ToString(),
            string.Join(',', parts.Domains.Select(d => d.ToString())), parts.RepositoryId);
    }

    /// <summary>What an agent's site delete request hands the approval queue (AC-17).</summary>
    public static ApprovalRequest RequestFor(SiteRow site, Parts parts, long deployments, string? url, string? reason, ApprovalAgent agent, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(site);
        ArgumentNullException.ThrowIfNull(parts);
        List<string> warnings = [];
        if (site.Production is not null)
        {
            warnings.Add(url is null ? "It is live: its production address will answer 404." : $"It is live: {url} will answer 404.");
        }

        if (parts.Domains.Count > 0)
        {
            warnings.Add(parts.Domains.Count == 1 ? "1 custom domain is detached." : string.Create(CultureInfo.InvariantCulture,
                $"{parts.Domains.Count} custom domains are detached."));
        }

        if (parts.RepositoryId is not null)
        {
            warnings.Add("Its GitHub link is removed.");
        }

        var lines = new[]
        {
            $"Delete site {site.Name} ({site.Id})",
            string.Create(CultureInfo.InvariantCulture,
                $"Its {deployments} deployment{(deployments == 1 ? "" : "s")} and their files are removed for good, and its name is free for any project."),
        };
        var preview = new ApprovalPreview(lines, Destructive: true, ChangesRules: false, [$"site {site.Name}"], warnings);
        return new ApprovalRequest(ApprovalKinds.SiteDelete, site.Id.Value, site.Id.ToString(), $"Delete site {site.Name}", reason, preview,
            Digest(site, parts), now + ApprovalLifetimes.Delete, agent);
    }
}

/// <summary>
/// The <c>site_delete</c> kind of approval (spec 0090, AC-17): the check reads the site on the app login without locks (a
/// gone site is runnable: its own delete event settles the approval); the run locks it by ID and deletes it through
/// <see cref="SiteDeletion"/> as the approving person, when its parts still hash to the digest.
/// </summary>
internal sealed class SiteDeleteApprovalTarget(NpgsqlDataSource database, SitesDbContext db, SiteDeletion deletion) : IApprovalTarget
{
    public string Kind => ApprovalKinds.SiteDelete;

    public string RequiredScope => ApiScopes.SitesWrite;

    public async Task<ApprovalTargetCheck> CheckAsync(ProjectId projectId, Guid targetId, byte[] digest, ApprovalId approvalId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(digest);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SitesSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var site = await SiteStore.FindByIdAsync(connection, transaction, projectId, SiteId.From(targetId), cancellationToken).ConfigureAwait(false);
        if (site is null)
        {
            return ApprovalTargetCheck.Runnable;
        }

        var parts = await SiteDeletion.PartsAsync(connection, transaction, site.Id, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return ApprovalDigests.Matches(SiteDeletion.Digest(site, parts), digest) ? ApprovalTargetCheck.Runnable : Changed(site.Name);
    }

    public async Task<ApprovalRunResult> RunAsync(ApprovalRun run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        var siteId = SiteId.From(run.TargetId);
        SiteDeleteResult result;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = SitesSql.Raw(db, transaction);
            var site = await SiteStore.FindByIdAsync(connection, raw, run.ProjectId, siteId, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
            if (site is null)
            {
                // Its own delete event settles this approval: a retry after this approval's own delete heals it.
                return ApprovalRunResult.Refused(SitesErrors.SiteNotFound, $"The site {siteId} no longer exists.");
            }

            // A domain pointed at the site takes the site row FOR SHARE, so none arrives now; locking the site's domains waits
            // out a move away, which then drops out of the read.
            var parts = await SiteDeletion.PartsAsync(connection, raw, site.Id, cancellationToken, "FOR UPDATE").ConfigureAwait(false);
            if (!ApprovalDigests.Matches(SiteDeletion.Digest(site, parts), run.Digest))
            {
                var changed = Changed(site.Name);
                return ApprovalRunResult.Void(changed.VoidReason!, changed.Detail!);
            }

            result = await deletion.DeleteAsync(connection, raw, site, run.ApprovalId, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await deletion.AfterCommitAsync(result, cancellationToken).ConfigureAwait(false);
        return ApprovalRunResult.Done;
    }

    private static ApprovalTargetCheck Changed(string name) =>
        new(ApprovalVoidReasons.TargetChanged,
            $"The site {name} changed its production deployment, had a custom domain pointed at it or away from it, or changed its GitHub link since the delete was asked for.");
}
