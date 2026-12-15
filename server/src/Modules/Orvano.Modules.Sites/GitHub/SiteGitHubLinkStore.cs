using System.Data.Common;
using Npgsql;
using Orvano.Modules.Sites.Persistence;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Sites;

namespace Orvano.Modules.Sites.GitHub;

/// <summary>A <c>sites.github_links</c> row (spec 0087, AC-2).</summary>
internal sealed record SiteLinkRow(SiteId SiteId, ProjectId ProjectId, long RepositoryId, string Repository, string ProductionBranch, string Folder,
    string Previews, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public IReadOnlyList<(string Name, object? Value)> AuditFields() =>
        [("repository", Repository), ("production_branch", ProductionBranch), ("folder", Folder), ("previews", Previews)];

    public SiteGitHubLink ToWire(string site, SiteGitHubLastDeployment? last) =>
        new(SiteId, site, RepositoryId, Repository, ProductionBranch, Folder, Previews, last, CreatedAt, UpdatedAt);

    public SiteGitHubLinkChanged Changed(string site) => new(SiteId, site, RepositoryId, Repository, ProductionBranch, Folder, Previews);

    /// <summary>
    /// The target a push of <paramref name="branch"/> has under this link (AC-5): <c>production</c> for the production
    /// branch; <c>preview</c> when previews are <c>all</c>, or <c>pull_requests</c> and the branch has an open pull
    /// request alias; else null.
    /// </summary>
    public string? TargetOf(string branch, bool hasPullRequest) => TargetOf(ProductionBranch, Previews, branch, hasPullRequest);

    public static string? TargetOf(string productionBranch, string previews, string branch, bool hasPullRequest) =>
        branch == productionBranch ? SiteDeploymentSources.Production
        : previews == SitePreviews.All || (previews == SitePreviews.PullRequests && hasPullRequest) ? SiteDeploymentSources.Preview
        : null;
}

/// <summary>A link one push matched, from <c>sites.find_github_links</c>.</summary>
internal sealed record SitePushLink(ProjectId ProjectId, SiteId SiteId, string Folder, string ProductionBranch, string Previews, bool HasPullRequest);

/// <summary>
/// Reads and writes <c>sites.github_links</c> with raw SQL (spec 0087, AC-2, AC-3). The cross project lookup by repository
/// runs only through the definer function <c>sites.find_github_links</c> (<c>FindGitHubLinksAllowListTests</c>).
/// </summary>
internal static class SiteGitHubLinkStore
{
    private const string Columns = "site_id, project_id, repository_id, repository, production_branch, folder, previews, created_at, updated_at";

    public static async Task<SiteLinkRow?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command($"SELECT {Columns} FROM sites.github_links WHERE site_id = $1", connection, transaction,
            SitesSql.Uuid(siteId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new SiteLinkRow(SiteId.From(reader.GetGuid(0)), ProjectId.From(reader.GetGuid(1)), reader.GetInt64(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5), reader.GetString(6), reader.GetFieldValue<DateTimeOffset>(7), reader.GetFieldValue<DateTimeOffset>(8))
            : null;
    }

    public static async Task UpsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteLinkRow link, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("""
            INSERT INTO sites.github_links (site_id, project_id, repository_id, repository, production_branch, folder, previews, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            ON CONFLICT (site_id) DO UPDATE
               SET repository_id = EXCLUDED.repository_id, repository = EXCLUDED.repository, production_branch = EXCLUDED.production_branch,
                   folder = EXCLUDED.folder, previews = EXCLUDED.previews, updated_at = EXCLUDED.updated_at
            """, connection, transaction, SitesSql.Uuid(link.SiteId.Value), SitesSql.Uuid(link.ProjectId.Value), SitesSql.Long(link.RepositoryId),
            SitesSql.Text(link.Repository), SitesSql.Text(link.ProductionBranch), SitesSql.Text(link.Folder), SitesSql.Text(link.Previews),
            SitesSql.Time(link.CreatedAt), SitesSql.Time(link.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("DELETE FROM sites.github_links WHERE site_id = $1", connection, transaction, SitesSql.Uuid(siteId.Value));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The site's newest deployment from GitHub by <c>git_pushed_at</c>, then <c>created_at</c> and ID (AC-3), or null.</summary>
    public static async Task<SiteGitHubLastDeployment?> LastDeploymentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, SiteId siteId,
        CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command("""
            SELECT id, status, git_repository, git_branch, git_commit, git_pushed_at, git_target, created_at FROM sites.deployments
             WHERE site_id = $1 AND git_branch IS NOT NULL
             ORDER BY git_pushed_at DESC, created_at DESC, id DESC LIMIT 1
            """, connection, transaction, SitesSql.Uuid(siteId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new SiteGitHubLastDeployment(SiteDeploymentId.From(reader.GetGuid(0)), reader.GetString(1),
                new SiteDeploymentGit(reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5), reader.GetString(6)),
                reader.GetFieldValue<DateTimeOffset>(7))
            : null;
    }

    /// <summary>
    /// Every link of the repository across all projects, in site ID order, at most <paramref name="limit"/>, with the total
    /// (AC-5). The only cross project read of links: the definer function passes the wall.
    /// </summary>
    public static async Task<(List<SitePushLink> Links, int Total)> FindForPushAsync(DbConnection connection, DbTransaction transaction, long repositoryId,
        string branch, int limit, CancellationToken cancellationToken)
    {
        await using var command = SitesSql.Command(
            "SELECT project_id, site_id, folder, production_branch, previews, has_pull_request, total FROM sites.find_github_links($1, $2, $3)",
            (NpgsqlConnection)connection, (NpgsqlTransaction)transaction, SitesSql.Long(repositoryId), SitesSql.Text(branch), SitesSql.Int(limit));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var links = new List<SitePushLink>();
        var total = 0;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            total = (int)reader.GetInt64(6);
            links.Add(new SitePushLink(ProjectId.From(reader.GetGuid(0)), SiteId.From(reader.GetGuid(1)), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetBoolean(5)));
        }

        return (links, total);
    }
}
