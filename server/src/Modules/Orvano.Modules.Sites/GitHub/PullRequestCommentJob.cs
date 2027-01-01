using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Sites.Deployments;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Ids;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.GitHub;

/// <summary>The states a preview comment shows (spec 0087, AC-11).</summary>
internal enum CommentState
{
    Closed,
    Waiting,
    Building,
    Failed,
    Ready,
}

/// <summary>
/// The text of a pull request's preview comment (spec 0087, AC-11): a hidden marker, the site's name and one state, built
/// only from Orvano's own values, never from anything the pull request or a push sent.
/// </summary>
internal static class CommentBody
{
    /// <summary>The hidden marker that opens every comment for <paramref name="siteId"/>.</summary>
    public static string Marker(SiteId siteId) => $"<!-- orvano:preview:{siteId} -->";

    public static string Build(SiteId siteId, string site, CommentState state, string? aliasUrl, string? previewUrl, string? commit, string? failureReason,
        DateTimeOffset at)
    {
        var text = new StringBuilder();
        text.AppendLine(Marker(siteId));
        text.Append("**Orvano preview** of the site `").Append(site).AppendLine("`");
        text.AppendLine();
        var shortCommit = commit is { Length: >= 7 } ? commit[..7] : commit;
        switch (state)
        {
            case CommentState.Closed:
                text.AppendLine("Closed: this pull request's preview address no longer serves.");
                break;
            case CommentState.Waiting:
                text.AppendLine("Waiting: no preview of this branch has been deployed yet.");
                break;
            case CommentState.Building:
                text.Append("Building `").Append(shortCommit).AppendLine("`.");
                AppendAddress(text, "Preview (an older deployment)", aliasUrl);
                break;
            case CommentState.Failed:
                text.Append("Failed: the deployment of `").Append(shortCommit).Append("` failed: ").Append(Words(failureReason)).AppendLine(".");
                AppendAddress(text, "Preview (an older deployment)", aliasUrl);
                break;
            case CommentState.Ready:
                text.Append("Ready: `").Append(shortCommit).AppendLine("`.");
                AppendAddress(text, "Preview", aliasUrl);
                AppendAddress(text, "This deployment", previewUrl);
                break;
        }

        text.AppendLine();
        text.Append("_Updated ").Append(at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)).Append(" UTC_");
        return text.ToString();
    }

    /// <summary>A failure reason in words.</summary>
    public static string Words(string? reason) => reason switch
    {
        "source_unavailable" => "GitHub refused the download",
        "source_too_large" => "the source is over a size limit",
        "source_invalid" => "the source breaks a rule",
        "limit_reached" => "the site or project reached a limit",
        "queue_timeout" => "it waited too long to start",
        "exit_code" => "the build command failed",
        "timeout" => "the build took too long",
        "out_of_memory" => "the build ran out of memory",
        _ => "see the deployment's log",
    };

    private static void AppendAddress(StringBuilder text, string label, string? url)
    {
        if (url is not null)
        {
            text.AppendLine();
            text.Append(label).Append(": ").AppendLine(url);
        }
    }
}

/// <summary>
/// <c>sites.pr_comment</c> (spec 0087, AC-11): keeps one comment per pull request and site up to date. Holds the session
/// advisory lock <c>orvano.sites.pr_comment:&lt;site&gt;:&lt;number&gt;</c> (busy tries again in 5 seconds), reads the alias and
/// the head branch's newest preview, builds the body from what it reads, edits or creates the comment through
/// <see cref="IGitHubPullRequests"/>, and stores the comment's ID (a named exception: no event).
/// </summary>
internal sealed partial class PullRequestCommentJob(
    SitesDbContext db,
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IGitHubPullRequests pullRequests,
    SiteAddresses addresses,
    ITenantLog tenantLog,
    SitesMetrics metrics,
    TimeProvider time,
    ILogger<PullRequestCommentJob> logger) : IJobHandler<SitePrComment>
{
    public static readonly TimeSpan BusyWait = TimeSpan.FromSeconds(5);

    public async Task HandleAsync(JobContext<SitePrComment> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var p = job.Payload;
        if (addresses.Base is not { } sites)
        {
            metrics.PrComment("skipped");
            return;
        }

        var key = string.Create(CultureInfo.InvariantCulture, $"orvano.sites.pr_comment:{p.SiteId}:{p.Number}");
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (var take = SitesSql.Command("SELECT pg_try_advisory_lock(hashtextextended($1, 0))", connection, null, SitesSql.Text(key)))
        {
            if (await take.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not true)
            {
                throw new JobRetryException(BusyWait);
            }
        }

        try
        {
            await PostAsync(job, sites, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await using var release = SitesSql.Command("SELECT pg_advisory_unlock(hashtextextended($1, 0))", connection, null, SitesSql.Text(key));
            await release.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task PostAsync(JobContext<SitePrComment> job, SitesBase sites, CancellationToken cancellationToken)
    {
        var p = job.Payload;
        var read = await ReadAsync(p, sites, cancellationToken).ConfigureAwait(false);
        if (read is null)
        {
            metrics.PrComment("skipped");
            return;
        }

        var (site, alias, repository, body) = read.Value;
        long commentId;
        try
        {
            commentId = await pullRequests.UpsertCommentAsync(repository, p.Number, alias.CommentId, body, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubSourceException e) when (e.Failure is GitHubSourceFailure.Forbidden or GitHubSourceFailure.NotFound or GitHubSourceFailure.NotConfigured)
        {
            metrics.PrComment("forbidden");
            LogRefused(logger, p.ProjectId.Value, p.SiteId.Value, p.Number, e.Failure.ToString());
            tenantLog.Write(TenantLogEntry.SitePush(p.ProjectId, time.GetUtcNow(), site, alias.Repository ?? "", alias.Branch, null, p.Number,
                e.Failure == GitHubSourceFailure.NotFound ? "comment_not_found" : "comment_forbidden",
                "the GitHub App may need the Pull requests permission; see /docs/sites/github-deploys/#update-an-app-made-before-this-release"));
            return;
        }
        catch (GitHubSourceException e) when (e.IsTransient && job.Attempt < SitesJobs.PrComment.Options.MaxAttempts)
        {
            if (e.RetryAfter is { } wait)
            {
                throw new JobRetryException(wait);
            }

            throw;
        }
        catch (GitHubSourceException)
        {
            metrics.PrComment("failed");
            return;
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var (connection, raw) = SitesSql.Raw(db, transaction);
            if (await projects.HoldAsync(connection, raw, p.ProjectId, cancellationToken).ConfigureAwait(false))
            {
                await SitesSql.UseProjectAsync(connection, raw, p.ProjectId, cancellationToken).ConfigureAwait(false);
                await AliasStore.SetCommentAsync(connection, raw, p.SiteId, p.Number, repository.RepositoryId, commentId, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        metrics.PrComment(alias.CommentId == commentId ? "updated" : "created");
    }

    private async Task<(string Site, AliasRow Alias, GitHubRepositoryRef Repository, string Body)?> ReadAsync(SitePrComment p, SitesBase sites,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = SitesSql.Raw(db, transaction);
        if (!await projects.HoldAsync(connection, raw, p.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        await SitesSql.UseProjectAsync(connection, raw, p.ProjectId, cancellationToken).ConfigureAwait(false);
        var site = await SiteStore.FindByIdAsync(connection, raw, p.ProjectId, p.SiteId, cancellationToken).ConfigureAwait(false);
        var link = site is null ? null : await SiteGitHubLinkStore.FindAsync(connection, raw, site.Id, cancellationToken).ConfigureAwait(false);
        var alias = link is null ? null : await AliasStore.FindPullRequestAsync(connection, raw, p.SiteId, p.Number, cancellationToken).ConfigureAwait(false);
        if (site is null || link is null || alias is not { InstallationId: { } installation, Repository: { } repository })
        {
            return null;
        }

        var newest = await DeploymentStore.FindFirstAsync(connection, raw,
            "WHERE d.site_id = $1 AND d.git_branch = $2 AND d.git_repository_id = $3 AND d.git_target = 'preview' "
            + "ORDER BY d.git_pushed_at DESC, d.created_at DESC, d.id DESC LIMIT 1",
            cancellationToken, SitesSql.Uuid(site.Id.Value), SitesSql.Text(alias.Branch), SitesSql.Long(link.RepositoryId)).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        var aliasUrl = alias.DeploymentId is null ? null : sites.AliasUrl(site.Name, alias.Label);
        var state = !alias.IsOpen ? CommentState.Closed
            : newest is null ? CommentState.Waiting
            : newest.IsActive ? CommentState.Building
            : newest.Status == SiteDeploymentStates.Ready ? CommentState.Ready
            : CommentState.Failed;
        var body = CommentBody.Build(site.Id, site.Name, state, state == CommentState.Closed ? null : aliasUrl,
            state == CommentState.Ready ? sites.DeploymentUrl(site.Name, newest!.Id) : null, newest?.Git?.Commit, newest?.FailureReason, time.GetUtcNow());
        return (site.Name, alias, new GitHubRepositoryRef(installation, link.RepositoryId, repository), body);
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "GitHub refused the preview comment of pull request {Number} for site {SiteId} of project {ProjectId}: {Failure}")]
    private static partial void LogRefused(ILogger logger, Guid projectId, Guid siteId, int number, string failure);
}
