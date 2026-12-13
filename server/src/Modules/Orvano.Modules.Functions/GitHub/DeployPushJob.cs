using Microsoft.Extensions.Logging;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Functions.Builds;
using Orvano.Wire.Functions;

namespace Orvano.Modules.Functions.GitHub;

/// <summary>
/// <c>functions.deploy_push</c> (spec 0066, AC-9): checks the link and the order, asks GitHub whether the branch head is
/// still this commit, downloads and unpacks the linked folder, and inserts a queued build with <c>deploy</c> true through
/// <see cref="GitBuilds"/>. A refusal for good records a <c>failed</c> build; an outage, a rate limit or a full build cap
/// tries again, and on the last attempt records the build <c>failed</c>. Every outcome writes a tenant log entry (AC-18).
/// </summary>
internal sealed partial class DeployPushJob(
    GitBuilds builds,
    GitHubSourceFetch fetch,
    IGitHubSource github,
    ITenantLog tenantLog,
    FunctionsMetrics metrics,
    TimeProvider time,
    ILogger<DeployPushJob> logger) : IJobHandler<DeployPush>
{
    public async Task HandleAsync(JobContext<DeployPush> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var push = job.Payload;
        var lastTry = job.Attempt >= FunctionsJobs.DeployPush.Options.MaxAttempts;
        var folder = await LinkFolderAsync(push, cancellationToken).ConfigureAwait(false);
        if (folder is null)
        {
            End(push, PushOutcomes.LinkChanged, null);
            return;
        }

        var source = new GitSource(push.RepositoryId, push.Repository, push.Branch, folder, push.Commit, push.ReceivedAt, CheckOrder: true);
        if (await builds.PrecheckAsync(push.ProjectId, push.FunctionId, source, cancellationToken).ConfigureAwait(false) is { } early)
        {
            End(push, early.Outcome, null);
            return;
        }

        var repository = new GitHubRepositoryRef(push.InstallationId, push.RepositoryId, push.Repository);
        string tempPath;
        PackedSource packed;
        try
        {
            var head = await github.ResolveHeadAsync(repository, push.Branch, cancellationToken).ConfigureAwait(false);
            if (head != push.Commit)
            {
                End(push, PushOutcomes.Superseded, head is null ? "the branch is gone" : "the branch moved past this commit");
                return;
            }

            (tempPath, packed) = await fetch.FetchAsync(repository, push.Commit, folder, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubSourceException e) when (e.Failure == GitHubSourceFailure.TooLarge)
        {
            await FailAsync(push, source, FunctionBuildFailures.SourceTooLarge,
                "build not started: the commit's archive is larger than Functions:GitHub:MaxArchiveMb", cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (GitHubSourceException e) when (e.IsTransient && !lastTry)
        {
            LogRetry(logger, push.ProjectId.Value, push.FunctionId.Value, e.Failure == GitHubSourceFailure.RateLimited ? "rate_limited" : "unavailable", job.Attempt);
            if (e.RetryAfter is { } wait)
            {
                throw new JobRetryException(wait);
            }

            throw;
        }
        catch (GitHubSourceException e)
        {
            await FailAsync(push, source, FunctionBuildFailures.SourceUnavailable, UnavailableLine(e.Failure), cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (SourceTooLargeException e)
        {
            await FailAsync(push, source, FunctionBuildFailures.SourceTooLarge, $"build not started: {e.Message}", cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (SourceRefusedException e)
        {
            await FailAsync(push, source, FunctionBuildFailures.SourceInvalid, $"build not started: {e.Message}", cancellationToken).ConfigureAwait(false);
            return;
        }

        var result = await builds.QueueAsync(push.ProjectId, push.FunctionId, source, tempPath, packed, cancellationToken).ConfigureAwait(false);
        if (result.CapFull)
        {
            if (!lastTry)
            {
                LogRetry(logger, push.ProjectId.Value, push.FunctionId.Value, "build_limit", job.Attempt);
                throw new JobRetryException(TimeSpan.FromSeconds(30) * Math.Pow(2, Math.Min(job.Attempt - 1, 5)));
            }

            await FailAsync(push, source, FunctionBuildFailures.QueueTimeout, "build not started: the project had the most active builds allowed",
                cancellationToken).ConfigureAwait(false);
            return;
        }

        End(push, result.Outcome, null);
    }

    private static string UnavailableLine(GitHubSourceFailure failure) => failure switch
    {
        GitHubSourceFailure.NotConfigured => "build not started: this instance has no GitHub App",
        GitHubSourceFailure.NotFound => "build not started: GitHub did not find the repository or commit; the App may no longer be installed on it",
        GitHubSourceFailure.Forbidden => "build not started: GitHub refused the App access to the repository",
        GitHubSourceFailure.RateLimited => "build not started: GitHub's rate limit held past the last try",
        _ => "build not started: GitHub could not be reached in time",
    };

    private async Task<string?> LinkFolderAsync(DeployPush push, CancellationToken cancellationToken) =>
        await builds.LinkFolderAsync(push.ProjectId, push.FunctionId, push.RepositoryId, push.Branch, cancellationToken).ConfigureAwait(false);

    private async Task FailAsync(DeployPush push, GitSource source, string reason, string line, CancellationToken cancellationToken)
    {
        var result = await builds.FailAsync(push.ProjectId, push.FunctionId, source, reason, line, cancellationToken).ConfigureAwait(false);
        End(push, result.Outcome, result.Outcome == PushOutcomes.Failed ? reason : null);
    }

    private void End(DeployPush push, string outcome, string? reason)
    {
        metrics.PushDeploy(outcome);
        tenantLog.Write(TenantLogEntry.PushDeploy(push.ProjectId, push.FunctionId, time.GetUtcNow(), push.Repository, push.Branch, push.Commit, outcome, reason));
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Push deploy for function {FunctionId} of project {ProjectId} will try again after {Reason} (attempt {Attempt}).")]
    private static partial void LogRetry(ILogger logger, Guid projectId, Guid functionId, string reason, int attempt);
}
