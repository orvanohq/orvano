using System.Data.Common;
using Npgsql;
using Orvano.Modules.Functions.Builds;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.GitHub;

/// <summary>A <c>functions.github_links</c> row.</summary>
internal sealed record GitHubLinkRow(FunctionId FunctionId, ProjectId ProjectId, long RepositoryId, string Repository, string Branch, string Folder,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public IReadOnlyList<(string Name, object? Value)> AuditFields() => [("repository", Repository), ("branch", Branch), ("folder", Folder)];

    public FunctionGitHubLink ToWire(string function, FunctionGitHubLastBuild? lastBuild) =>
        new(function, RepositoryId, Repository, Branch, Folder, CreatedAt, UpdatedAt, lastBuild);
}

/// <summary>A link one push matched, from <c>functions.find_github_links</c>.</summary>
internal sealed record PushLink(ProjectId ProjectId, FunctionId FunctionId, string Folder);

/// <summary>
/// Reads and writes <c>functions.github_links</c> with raw SQL (spec 0066, AC-8). The cross project lookup by repository and
/// branch runs only through the definer function <c>functions.find_github_links</c>.
/// </summary>
internal static class GitHubLinkStore
{
    private const string Columns = "function_id, project_id, repository_id, repository, branch, folder, created_at, updated_at";

    public static async Task<GitHubLinkRow?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FunctionId functionId, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command($"SELECT {Columns} FROM functions.github_links WHERE function_id = $1", connection, transaction,
            FunctionsSql.Uuid(functionId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new GitHubLinkRow(FunctionId.From(reader.GetGuid(0)), ProjectId.From(reader.GetGuid(1)), reader.GetInt64(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5), reader.GetFieldValue<DateTimeOffset>(6), reader.GetFieldValue<DateTimeOffset>(7))
            : null;
    }

    public static async Task UpsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, GitHubLinkRow link, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("""
            INSERT INTO functions.github_links (function_id, project_id, repository_id, repository, branch, folder, created_at, updated_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
            ON CONFLICT (function_id) DO UPDATE
               SET repository_id = EXCLUDED.repository_id, repository = EXCLUDED.repository, branch = EXCLUDED.branch, folder = EXCLUDED.folder,
                   updated_at = EXCLUDED.updated_at
            """, connection, transaction, FunctionsSql.Uuid(link.FunctionId.Value), FunctionsSql.Uuid(link.ProjectId.Value), FunctionsSql.Long(link.RepositoryId),
            FunctionsSql.Text(link.Repository), FunctionsSql.Text(link.Branch), FunctionsSql.Text(link.Folder), FunctionsSql.Time(link.CreatedAt),
            FunctionsSql.Time(link.UpdatedAt));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<bool> DeleteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FunctionId functionId, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("DELETE FROM functions.github_links WHERE function_id = $1", connection, transaction,
            FunctionsSql.Uuid(functionId.Value));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>The function's newest build from GitHub by <c>git_pushed_at</c>, then <c>created_at</c>, or null.</summary>
    public static async Task<FunctionGitHubLastBuild?> LastBuildAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, FunctionId functionId,
        CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("""
            SELECT id, status, git_commit, created_at FROM functions.builds
             WHERE function_id = $1 AND git_pushed_at IS NOT NULL
             ORDER BY git_pushed_at DESC, created_at DESC, id DESC LIMIT 1
            """, connection, transaction, FunctionsSql.Uuid(functionId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new FunctionGitHubLastBuild(BuildId.From(reader.GetGuid(0)), BuildStatus.Parse(reader.GetString(1)), reader.GetString(2),
                reader.GetFieldValue<DateTimeOffset>(3))
            : null;
    }

    /// <summary>The newest GitHub build of the function by <c>git_pushed_at</c>: its push time, commit and status, or null.</summary>
    public static async Task<(DateTimeOffset PushedAt, string Commit, string Status)?> NewestPushAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        FunctionId functionId, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("""
            SELECT git_pushed_at, git_commit, status FROM functions.builds
             WHERE function_id = $1 AND git_pushed_at IS NOT NULL
             ORDER BY git_pushed_at DESC, created_at DESC, id DESC LIMIT 1
            """, connection, transaction, FunctionsSql.Uuid(functionId.Value));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (reader.GetFieldValue<DateTimeOffset>(0), reader.GetString(1), reader.GetString(2))
            : null;
    }

    /// <summary>
    /// Every link of the repository and branch across all projects, in function ID order, at most <paramref name="limit"/>
    /// (AC-7). The only cross project read of links: the definer function passes the wall.
    /// </summary>
    public static async Task<(List<PushLink> Links, int Total)> FindForPushAsync(DbConnection connection, DbTransaction transaction, long repositoryId, string branch,
        int limit, CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("SELECT project_id, function_id, folder FROM functions.find_github_links($1, $2)",
            (NpgsqlConnection)connection, (NpgsqlTransaction)transaction, FunctionsSql.Long(repositoryId), FunctionsSql.Text(branch));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var links = new List<PushLink>();
        var total = 0;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            total++;
            if (links.Count < limit)
            {
                links.Add(new PushLink(ProjectId.From(reader.GetGuid(0)), FunctionId.From(reader.GetGuid(1)), reader.GetString(2)));
            }
        }

        return (links, total);
    }
}
