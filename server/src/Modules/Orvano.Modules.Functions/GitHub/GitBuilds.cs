using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Builds;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Functions.Builds;
using Orvano.Modules.Functions.Functions;
using Orvano.Modules.Functions.Persistence;
using Orvano.Wire.Events;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.GitHub;

/// <summary>Where a GitHub build takes its source, and the link it was made for.</summary>
/// <param name="RepositoryId">The link's repository ID, checked again under the function's row lock.</param>
/// <param name="Repository">The repository's <c>owner/name</c> stored on the build.</param>
/// <param name="Branch">The branch.</param>
/// <param name="Folder">The link's folder, checked again under the lock.</param>
/// <param name="Commit">The commit, 40 lowercase hex characters.</param>
/// <param name="PushedAt">The push's <c>received_at</c>, or the clock for deploy now.</param>
/// <param name="CheckOrder">Whether a newer push or the same commit ends it (pushes, AC-9 step 2), or not (deploy now).</param>
internal sealed record GitSource(long RepositoryId, string Repository, string Branch, string Folder, string Commit, DateTimeOffset PushedAt, bool CheckOrder)
{
    public FunctionBuildGit Wire => new(Repository, Branch, Commit, PushedAt);
}

/// <summary>The words a push deploy ends with (spec 0066, AC-18).</summary>
internal static class PushOutcomes
{
    public const string Queued = "queued";
    public const string Skipped = "skipped";
    public const string Superseded = "superseded";
    public const string LinkChanged = "link_changed";
    public const string DuplicateCommit = "duplicate_commit";
    public const string Failed = "failed";
}

/// <summary>What <see cref="GitBuilds"/> did: an outcome word, and the build it made, if any.</summary>
internal sealed record GitBuildResult(string Outcome, BuildRow? Build, string? FunctionName, bool CapFull = false);

/// <summary>
/// Makes builds from GitHub (spec 0066, AC-9 step 5 and AC-10): under <see cref="IProjectDirectory.HoldAsync"/> and the
/// function's row lock it checks the link and, for a push, the order again, then inserts a <c>queued</c> build with
/// <c>deploy</c> true and the git fields as an upload with <c>deploy=true</c> does, or a <c>failed</c> one with its reason
/// and one <c>system</c> log line.
/// </summary>
internal sealed class GitBuilds(
    FunctionsDbContext db,
    ITenantContext tenant,
    IProjectDirectory projects,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IJobQueue queue,
    SourceFiles sources,
    RuntimeImages images,
    IOptions<FunctionsOptions> options,
    TimeProvider time)
{
    /// <summary>The SHA-256 of no bytes, the hash of a failed GitHub build that kept no source.</summary>
    public const string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    /// <summary>
    /// The folder of the function's link when the function and its link still name <paramref name="repositoryId"/> and
    /// <paramref name="branch"/>, else null (AC-9 step 1), in a short transaction holding the project.
    /// </summary>
    public async Task<string?> LinkFolderAsync(ProjectId projectId, FunctionId functionId, long repositoryId, string branch, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        await FunctionsSql.UseProjectAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var link = await GitHubLinkStore.FindAsync(connection, raw, functionId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return link is not null && link.ProjectId == projectId && link.RepositoryId == repositoryId && link.Branch == branch ? link.Folder : null;
    }

    /// <summary>
    /// Ends <c>superseded</c> or <c>duplicate_commit</c> before any download (AC-9 step 2), or null to go on. Reads under
    /// the project wall in its own short transaction, after the link check.
    /// </summary>
    public async Task<GitBuildResult?> PrecheckAsync(ProjectId projectId, FunctionId functionId, GitSource source, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        await FunctionsSql.UseProjectAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
        {
            return new GitBuildResult(PushOutcomes.LinkChanged, null, null);
        }

        var result = await CheckAsync(connection, raw, projectId, functionId, source, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return result.Outcome is null ? null : new GitBuildResult(result.Outcome, null, result.Function?.Name);
    }

    /// <summary>
    /// Inserts a queued build from the checked tar at <paramref name="tempPath"/> (owned: placed or deleted), its
    /// <c>functions.run_build</c> job and <c>function_build.created</c>. <see cref="GitBuildResult.CapFull"/> when the
    /// project already has the most active builds allowed, with nothing written.
    /// </summary>
    public async Task<GitBuildResult> QueueAsync(ProjectId projectId, FunctionId functionId, GitSource source, string tempPath, PackedSource packed,
        CancellationToken cancellationToken)
    {
        var placed = false;
        try
        {
            var now = time.GetUtcNow();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var (connection, raw) = FunctionsSql.Raw(db, transaction);
            await FunctionsSql.UseProjectAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
            if (!await projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
            {
                return new GitBuildResult(PushOutcomes.LinkChanged, null, null);
            }

            var check = await CheckAsync(connection, raw, projectId, functionId, source, cancellationToken).ConfigureAwait(false);
            if (check.Outcome is { } ended)
            {
                return new GitBuildResult(ended, null, check.Function?.Name);
            }

            var function = check.Function!;
            await FunctionsSql.LockBuildsAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
            if (await BuildStore.CountActiveAsync(connection, raw, projectId, buildingOnly: false, cancellationToken).ConfigureAwait(false)
                >= options.Value.Builds.MaxActivePerProject)
            {
                return new GitBuildResult(PushOutcomes.Queued, null, function.Name, CapFull: true);
            }

            var build = await InsertAsync(connection, raw, function, source, BuildStatus.Queued, null, packed.Bytes, packed.Sha256, now, cancellationToken)
                .ConfigureAwait(false);
            await queue.EnqueueAsync(connection, raw, FunctionsJobs.RunBuild, new RunBuild(projectId, build.Id),
                new EnqueueOptions { DedupeKey = $"functions.run_build:{build.Id}", OrganizationId = tenant.OrganizationId, ProjectId = projectId },
                cancellationToken).ConfigureAwait(false);
            await BuildStore.WriteEventAsync(outbox, audit, connection, raw, FunctionBuildChanged.Created, tenant.OrganizationId, build, function.Name, null, now,
                cancellationToken).ConfigureAwait(false);
            sources.Place(tempPath, projectId, build.Id);
            placed = true;
            try
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (CommitFailure.ProvesRollback(exception))
            {
                // Any other failed commit may have gone through: the source stays, and the trim removes it if no build names it.
                sources.Delete(projectId, build.Id);
                throw;
            }

            return new GitBuildResult(PushOutcomes.Queued, build, function.Name);
        }
        finally
        {
            if (!placed)
            {
                SourceFiles.TryDelete(tempPath);
            }
        }
    }

    /// <summary>
    /// Records a build that failed before it started (AC-9): <c>failed</c> with <paramref name="reason"/>, <c>deploy</c>
    /// true, the git fields, no source, and <paramref name="line"/> as its one <c>system</c> log line, writing
    /// <c>function_build.created</c> and <c>function_build.failed</c> in one transaction.
    /// </summary>
    public async Task<GitBuildResult> FailAsync(ProjectId projectId, FunctionId functionId, GitSource source, string reason, string line,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var (connection, raw) = FunctionsSql.Raw(db, transaction);
        await FunctionsSql.UseProjectAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, raw, projectId, cancellationToken).ConfigureAwait(false))
        {
            return new GitBuildResult(PushOutcomes.LinkChanged, null, null);
        }

        var check = await CheckAsync(connection, raw, projectId, functionId, source with { CheckOrder = false }, cancellationToken).ConfigureAwait(false);
        if (check.Outcome is { } ended)
        {
            return new GitBuildResult(ended, null, check.Function?.Name);
        }

        var function = check.Function!;
        var queued = await InsertAsync(connection, raw, function, source, BuildStatus.Queued, null, 0, EmptySha256, now, cancellationToken).ConfigureAwait(false);
        await BuildStore.WriteEventAsync(outbox, audit, connection, raw, FunctionBuildChanged.Created, tenant.OrganizationId, queued, function.Name, null, now,
            cancellationToken).ConfigureAwait(false);
        var logged = await BuildLogs.AppendAsync(connection, raw, queued, [new PendingLine(FunctionBuildLogSource.System, line)],
            options.Value.Builds.MaxLogBytes, now, cancellationToken).ConfigureAwait(false);
        await BuildStore.FinishAsync(connection, raw, queued.Id, BuildStatus.Queued, BuildStatus.Failed, reason, null, null, null, now, cancellationToken)
            .ConfigureAwait(false);
        var failed = logged with { Status = BuildStatus.Failed, FailureReason = reason, FinishedAt = now };
        await BuildStore.WriteEventAsync(outbox, audit, connection, raw, FunctionBuildChanged.Failed, tenant.OrganizationId, failed, function.Name,
            BuildStatus.Queued, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new GitBuildResult(PushOutcomes.Failed, failed, function.Name);
    }

    /// <summary>
    /// Under the function's row lock: the function and its link still as <paramref name="source"/> names them
    /// (<c>link_changed</c> otherwise), and for a push no newer push and no live build of the same commit.
    /// </summary>
    private static async Task<(string? Outcome, FunctionRow? Function)> CheckAsync(NpgsqlConnection connection, NpgsqlTransaction raw, ProjectId projectId,
        FunctionId functionId, GitSource source, CancellationToken cancellationToken)
    {
        var function = await FindLockedAsync(connection, raw, projectId, functionId, cancellationToken).ConfigureAwait(false);
        if (function is null)
        {
            return (PushOutcomes.LinkChanged, null);
        }

        var link = await GitHubLinkStore.FindAsync(connection, raw, functionId, cancellationToken).ConfigureAwait(false);
        if (link is null || link.RepositoryId != source.RepositoryId || link.Branch != source.Branch || link.Folder != source.Folder)
        {
            return (PushOutcomes.LinkChanged, function);
        }

        if (source.CheckOrder && await GitHubLinkStore.NewestPushAsync(connection, raw, functionId, cancellationToken).ConfigureAwait(false) is { } newest)
        {
            if (newest.PushedAt > source.PushedAt)
            {
                return (PushOutcomes.Superseded, function);
            }

            if (newest.Commit == source.Commit && newest.Status is not (BuildStatus.Failed or BuildStatus.Canceled))
            {
                return (PushOutcomes.DuplicateCommit, function);
            }
        }

        return (null, function);
    }

    private static async Task<FunctionRow?> FindLockedAsync(NpgsqlConnection connection, NpgsqlTransaction raw, ProjectId projectId, FunctionId functionId,
        CancellationToken cancellationToken)
    {
        await using var command = FunctionsSql.Command("SELECT name FROM functions.functions WHERE id = $1 AND project_id = $2 FOR UPDATE", connection, raw,
            FunctionsSql.Uuid(functionId.Value), FunctionsSql.Uuid(projectId.Value));
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string name)
        {
            return null;
        }

        return await FunctionStore.FindAsync(connection, raw, projectId, name, cancellationToken).ConfigureAwait(false);
    }

    private async Task<BuildRow> InsertAsync(NpgsqlConnection connection, NpgsqlTransaction raw, FunctionRow function, GitSource source, string status,
        string? reason, long bytes, string sha256, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var runtime = FunctionRuntimes.Find(function.Runtime)!;
        var build = new BuildRow(BuildId.New(), function.ProjectId, function.Id, runtime.Id, images.Reference(runtime), null, null, status, reason, null,
            new PackedSource(SourceFormat.GitHub, 0, "", 0).FormatName, bytes, sha256, 0, 0, false, now, null, null, true, null, source.Wire);
        await using var insert = FunctionsSql.Command("""
            INSERT INTO functions.builds (id, project_id, function_id, runtime, base_image, status, source_format, source_bytes, source_sha256, created_at, deploy,
                                          git_repository, git_branch, git_commit, git_pushed_at)
            VALUES ($1, $2, $3, $4, $5, $6, 'github', $7, $8, $9, true, $10, $11, $12, $13)
            """, connection, raw, FunctionsSql.Uuid(build.Id.Value), FunctionsSql.Uuid(function.ProjectId.Value), FunctionsSql.Uuid(function.Id.Value),
            FunctionsSql.Text(build.Runtime), FunctionsSql.Text(build.BaseImage), FunctionsSql.Text(status), FunctionsSql.Long(bytes), FunctionsSql.Text(sha256),
            FunctionsSql.Time(now), FunctionsSql.Text(source.Repository), FunctionsSql.Text(source.Branch), FunctionsSql.Text(source.Commit),
            FunctionsSql.Time(source.PushedAt));
        await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return build;
    }
}
