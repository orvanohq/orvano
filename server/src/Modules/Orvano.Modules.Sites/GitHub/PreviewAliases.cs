using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Sites.Deployments;
using Orvano.Modules.Sites.Persistence;
using Orvano.Modules.Sites.Serving;
using Orvano.Modules.Sites.Sites;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.GitHub;

/// <summary>A <c>sites.aliases</c> row (spec 0087, AC-8).</summary>
internal sealed record AliasRow(SiteId SiteId, string Label, ProjectId ProjectId, string Kind, string Branch, int? PullRequest, SiteDeploymentId? DeploymentId,
    DateTimeOffset? ClosedAt, DateTimeOffset? EventAt, long? InstallationId, string? Repository, long? CommentId, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public const string BranchKind = "branch";

    public const string PullRequestKind = "pull_request";

    public bool IsOpen => ClosedAt is null;

    public SiteAliasChanged Changed(string site) => new(SiteId, site, Label, Kind, Branch, PullRequest, DeploymentId, ClosedAt is not null);

    public IReadOnlyList<(string Name, object? Value)> AuditFields() =>
        [("label", Label), ("deployment_id", DeploymentId?.ToString()), ("closed", ClosedAt is not null)];

    public SiteAlias ToWire(string site, SitesBase? sites) =>
        new(Label, sites?.AliasUrl(site, Label), Kind, Branch, PullRequest, DeploymentId, ClosedAt is not null, UpdatedAt);
}

/// <summary>
/// The alias label rule (spec 0087, AC-8): <c>pr-&lt;n&gt;</c> for a pull request; a branch's slug, or its hash form when
/// the slug is empty, too long, reads as a deployment ID or a pull request label, or is taken. Every label matches
/// <see cref="IsValid"/>, so it never equals a production or deployment preview label.
/// </summary>
internal static partial class AliasLabels
{
    /// <summary>Whether <paramref name="label"/> has an alias label's shape.</summary>
    public static bool IsValid(string? label) =>
        label is { Length: > 0 and <= 61 } && Shape().IsMatch(label) && !label.Contains("--", StringComparison.Ordinal);

    /// <summary>The label of pull request <paramref name="number"/>.</summary>
    public static string ForPullRequest(int number) => "pr-" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A branch name's slug: lowercase ASCII, each run of other characters one <c>-</c>, <c>-</c> trimmed from both ends.</summary>
    public static string Slug(string branch)
    {
        ArgumentNullException.ThrowIfNull(branch);
        var builder = new StringBuilder(branch.Length);
        var dash = false;
        foreach (var c in branch)
        {
            var lower = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
            if (lower is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                builder.Append(lower);
                dash = false;
            }
            else if (!dash)
            {
                builder.Append('-');
                dash = true;
            }
        }

        return builder.ToString().Trim('-');
    }

    /// <summary>The label for <paramref name="branch"/> of site <paramref name="site"/>, or null when even its hash form is taken.</summary>
    public static string? ForBranch(string branch, string site, Func<string, bool> taken)
    {
        ArgumentNullException.ThrowIfNull(site);
        ArgumentNullException.ThrowIfNull(taken);
        var max = 61 - site.Length;
        var slug = Slug(branch);
        if (slug.Length > 0 && slug.Length <= max && !LooksLikeDeployment(slug) && !PullRequestShape().IsMatch(slug) && !taken(slug))
        {
            return slug;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(branch)))[..6];
        var cut = slug[..Math.Min(slug.Length, Math.Max(0, max - 7))].TrimEnd('-');
        var hashed = cut.Length > 0 ? cut + "-" + hash : "b-" + hash;
        if (PullRequestShape().IsMatch(hashed))
        {
            hashed = "b-" + hash;
        }

        return taken(hashed) ? null : hashed;
    }

    private static bool LooksLikeDeployment(string slug) => slug.Length == 26 && SiteDeploymentId.TryParse("sdp_" + slug, null, out _);

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Shape();

    [GeneratedRegex("^pr-[0-9]+\\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PullRequestShape();
}

/// <summary>Reads and writes <c>sites.aliases</c> with raw SQL in the caller's transaction (spec 0087, AC-8, AC-15).</summary>
internal static class AliasStore
{
    private const string Columns = """
        site_id, label, project_id, kind, branch, pull_request, deployment_id, closed_at, event_at, installation_id, repository, comment_id, created_at, updated_at
        """;

    public static async Task<List<AliasRow>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId, CancellationToken cancellationToken,
        string? afterLabel = null, int limit = int.MaxValue)
    {
        await using var command = SitesSql.Command(
            $"SELECT {Columns} FROM sites.aliases WHERE site_id = $1 AND ($2::text IS NULL OR label > $2) ORDER BY label LIMIT $3",
            connection, transaction, SitesSql.Uuid(siteId.Value), SitesSql.Text(afterLabel), SitesSql.Long(limit));
        return await ReadAllAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<AliasRow?> FindBranchAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId, string branch,
        CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command($"SELECT {Columns} FROM sites.aliases WHERE site_id = $1 AND kind = 'branch' AND branch = $2",
            connection, transaction, SitesSql.Uuid(siteId.Value), SitesSql.Text(branch));
        return (await ReadAllAsync(command, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
    }

    public static async Task<AliasRow?> FindPullRequestAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId, int number,
        CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command($"SELECT {Columns} FROM sites.aliases WHERE site_id = $1 AND kind = 'pull_request' AND pull_request = $2",
            connection, transaction, SitesSql.Uuid(siteId.Value), SitesSql.Int(number));
        return (await ReadAllAsync(command, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
    }

    /// <summary>The site's open pull request aliases whose head branch is <paramref name="branch"/>.</summary>
    public static async Task<List<AliasRow>> OpenPullRequestsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId, string branch,
        CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command(
            $"SELECT {Columns} FROM sites.aliases WHERE site_id = $1 AND kind = 'pull_request' AND closed_at IS NULL AND branch = $2 ORDER BY label",
            connection, transaction, SitesSql.Uuid(siteId.Value), SitesSql.Text(branch));
        return await ReadAllAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AliasRow alias, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command($"""
            INSERT INTO sites.aliases ({Columns}) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
            """, connection, transaction, Parameters(alias));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes an alias read under the site row lock. Never its <c>comment_id</c>: the comment job stores that without the
    /// lock (<see cref="SetCommentAsync"/>), so the value read here may be out of date.
    /// </summary>
    public static async Task UpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AliasRow alias, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("""
            UPDATE sites.aliases
               SET branch = $5, deployment_id = $7, closed_at = $8, event_at = $9, installation_id = $10, repository = $11, updated_at = $14
             WHERE site_id = $1 AND label = $2 AND project_id = $3 AND kind = $4 AND pull_request IS NOT DISTINCT FROM $6 AND created_at = $13
            """, connection, transaction, Parameters(alias));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId, string label, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("DELETE FROM sites.aliases WHERE site_id = $1 AND label = $2", connection, transaction,
            SitesSql.Uuid(siteId.Value), SitesSql.Text(label));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records a pull request comment's ID (a named exception of spec 0087, AC-17: no event), only while the site is still
    /// linked to <paramref name="repositoryId"/>, where the comment is.
    /// </summary>
    public static async Task SetCommentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId, int number, long repositoryId,
        long commentId, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("""
            UPDATE sites.aliases SET comment_id = $3
             WHERE site_id = $1 AND kind = 'pull_request' AND pull_request = $2
               AND EXISTS (SELECT 1 FROM sites.github_links WHERE site_id = $1 AND repository_id = $4)
            """, connection, transaction, SitesSql.Uuid(siteId.Value), SitesSql.Int(number), SitesSql.Long(commentId), SitesSql.Long(repositoryId));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static NpgsqlParameter[] Parameters(AliasRow a) =>
    [
        SitesSql.Uuid(a.SiteId.Value), SitesSql.Text(a.Label), SitesSql.Uuid(a.ProjectId.Value), SitesSql.Text(a.Kind), SitesSql.Text(a.Branch),
        SitesSql.IntOrNull(a.PullRequest), SitesSql.UuidOrNull(a.DeploymentId?.Value), SitesSql.TimeOrNull(a.ClosedAt), SitesSql.TimeOrNull(a.EventAt),
        SitesSql.LongOrNull(a.InstallationId), SitesSql.Text(a.Repository), SitesSql.LongOrNull(a.CommentId), SitesSql.Time(a.CreatedAt), SitesSql.Time(a.UpdatedAt),
    ];

    private static async Task<List<AliasRow>> ReadAllAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<AliasRow>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new AliasRow(SiteId.From(reader.GetGuid(0)), reader.GetString(1), ProjectId.From(reader.GetGuid(2)), reader.GetString(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5), reader.IsDBNull(6) ? null : SiteDeploymentId.From(reader.GetGuid(6)),
                reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7), reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
                reader.IsDBNull(9) ? null : reader.GetInt64(9), SitesSql.TextOrNull(reader, 10), reader.IsDBNull(11) ? null : reader.GetInt64(11),
                reader.GetFieldValue<DateTimeOffset>(12), reader.GetFieldValue<DateTimeOffset>(13)));
        }

        return rows;
    }
}

/// <summary>
/// The alias changes of spec 0087: the alias step a GitHub preview deployment runs when it is ready (AC-8), the removals a
/// link change, a branch deletion or the prune makes, and the pull request comment queue (AC-11). Every change writes its
/// <c>site_alias.*</c> event and audit row in the caller's transaction; the caller empties the route cache after commit.
/// </summary>
internal sealed class PreviewAliases(IOutboxWriter outbox, IAuditWriter audit, IJobQueue queue, ITenantLog tenantLog, IOptions<SitesOptions> options)
{
    /// <summary>
    /// The alias step (AC-8) for <paramref name="deployment"/>, a GitHub preview that is now <c>ready</c>, under the site row
    /// lock the caller holds. Answers whether an alias changed.
    /// </summary>
    public async Task<bool> MoveAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OrganizationId? organizationId, SiteRow site,
        DeploymentRow deployment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (deployment.Git is not { Target: SiteDeploymentSources.Preview } git || deployment.Status != SiteDeploymentStates.Ready)
        {
            return false;
        }

        var link = await SiteGitHubLinkStore.FindAsync(connection, transaction, site.Id, cancellationToken).ConfigureAwait(false);
        if (link is null || link.RepositoryId != deployment.GitRepositoryId || link.Previews == SitePreviews.None || git.Branch == link.ProductionBranch)
        {
            return false;
        }

        var changed = false;
        if (link.Previews == SitePreviews.All)
        {
            var alias = await AliasStore.FindBranchAsync(connection, transaction, site.Id, git.Branch, cancellationToken).ConfigureAwait(false);
            if (alias is null)
            {
                var all = await AliasStore.ListAsync(connection, transaction, site.Id, cancellationToken).ConfigureAwait(false);
                if (all.Count >= options.Value.GitHub.MaxAliasesPerSite)
                {
                    tenantLog.Write(TenantLogEntry.SitePush(site.ProjectId, now, site.Name, link.Repository, git.Branch, git.Commit, null, "alias_cap",
                        $"the site holds {options.Value.GitHub.MaxAliasesPerSite} aliases (Sites:GitHub:MaxAliasesPerSite)"));
                }
                else
                {
                    var labels = all.Select(a => a.Label).ToHashSet(StringComparer.Ordinal);
                    var label = AliasLabels.ForBranch(git.Branch, site.Name, labels.Contains);
                    if (label is null)
                    {
                        tenantLog.Write(TenantLogEntry.SitePush(site.ProjectId, now, site.Name, link.Repository, git.Branch, git.Commit, null, "label_taken",
                            "another alias holds this branch's label"));
                    }
                    else
                    {
                        var created = new AliasRow(site.Id, label, site.ProjectId, AliasRow.BranchKind, git.Branch, null, deployment.Id, null, null, null, null, null,
                            now, now);
                        await AliasStore.InsertAsync(connection, transaction, created, cancellationToken).ConfigureAwait(false);
                        await WriteAsync(connection, transaction, SiteAliasChanged.Created, organizationId, site.Name, null, created, now, cancellationToken)
                            .ConfigureAwait(false);
                        changed = true;
                    }
                }
            }
            else
            {
                changed |= await MoveOneAsync(connection, transaction, organizationId, site, alias, deployment, now, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (var open in await AliasStore.OpenPullRequestsAsync(connection, transaction, site.Id, git.Branch, cancellationToken).ConfigureAwait(false))
        {
            changed |= await MoveOneAsync(connection, transaction, organizationId, site, open, deployment, now, cancellationToken).ConfigureAwait(false);
        }

        return changed;
    }

    /// <summary>Points <paramref name="alias"/> at <paramref name="deployment"/> when it was pushed no earlier than the one it names (AC-8).</summary>
    public async Task<bool> MoveOneAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OrganizationId? organizationId, SiteRow site, AliasRow alias,
        DeploymentRow deployment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (alias.DeploymentId == deployment.Id || !alias.IsOpen)
        {
            return false;
        }

        if (alias.DeploymentId is { } current
            && await DeploymentStore.FindAsync(connection, transaction, site.Id, current, cancellationToken).ConfigureAwait(false) is { } named
            && Compare(named, deployment) > 0)
        {
            return false;
        }

        var moved = alias with { DeploymentId = deployment.Id, UpdatedAt = now };
        await AliasStore.UpdateAsync(connection, transaction, moved, cancellationToken).ConfigureAwait(false);
        await WriteAsync(connection, transaction, SiteAliasChanged.Updated, organizationId, site.Name, alias, moved, now, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Deletes the aliases <paramref name="which"/> picks, each with <c>site_alias.deleted</c>; answers how many went.</summary>
    public async Task<int> DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OrganizationId? organizationId, SiteRow site,
        Func<AliasRow, bool> which, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var deleted = 0;
        foreach (var alias in await AliasStore.ListAsync(connection, transaction, site.Id, cancellationToken).ConfigureAwait(false))
        {
            if (!which(alias))
            {
                continue;
            }

            await AliasStore.DeleteAsync(connection, transaction, site.Id, alias.Label, cancellationToken).ConfigureAwait(false);
            await WriteAsync(connection, transaction, SiteAliasChanged.Deleted, organizationId, site.Name, alias, null, now, cancellationToken).ConfigureAwait(false);
            deleted++;
        }

        return deleted;
    }

    /// <summary>Queues <c>sites.pr_comment</c> for each open pull request alias of <paramref name="branch"/> (AC-11).</summary>
    public async Task QueueCommentsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OrganizationId? organizationId, ProjectId projectId,
        SiteId siteId, string branch, CancellationToken cancellationToken)
    {
        foreach (var open in await AliasStore.OpenPullRequestsAsync(connection, transaction, siteId, branch, cancellationToken).ConfigureAwait(false))
        {
            await QueueCommentAsync(connection, transaction, organizationId, projectId, siteId, open.PullRequest!.Value, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<JobId?> QueueCommentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OrganizationId? organizationId, ProjectId projectId,
        SiteId siteId, int number, CancellationToken cancellationToken) =>
        queue.EnqueueAsync(connection, transaction, SitesJobs.PrComment, new SitePrComment(projectId, siteId, number),
            new EnqueueOptions { OrganizationId = organizationId, ProjectId = projectId }, cancellationToken);

    public async Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EventDefinition<SiteAliasChanged> definition,
        OrganizationId? organizationId, string site, AliasRow? before, AliasRow? after, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var shown = after ?? before!;
        await outbox.WriteAsync(connection, transaction, definition, organizationId, shown.ProjectId, null, shown.Changed(site), now, cancellationToken)
            .ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(definition.Type, "site", shown.SiteId.ToString(),
            AuditDiff.Of(before?.AuditFields(), after?.AuditFields()), organizationId, shown.ProjectId, now), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The push order of a deployment: <c>git_pushed_at</c> (an upload's none first), then <c>created_at</c> and ID.</summary>
    public static int Compare(DeploymentRow a, DeploymentRow b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        var pushed = (a.Git?.PushedAt ?? DateTimeOffset.MinValue).CompareTo(b.Git?.PushedAt ?? DateTimeOffset.MinValue);
        if (pushed != 0)
        {
            return pushed;
        }

        var created = a.CreatedAt.CompareTo(b.CreatedAt);
        return created != 0 ? created : a.Id.Value.CompareTo(b.Id.Value);
    }
}
