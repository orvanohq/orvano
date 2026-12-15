using System.Globalization;
using System.Text.Json;
using Orvano.Contracts;
using Orvano.Modules.GitHub.App;
using Orvano.Modules.GitHub.Source;

namespace Orvano.Modules.GitHub.Client;

/// <summary>
/// <see cref="IGitHubPullRequests"/> (spec 0087, AC-12): edits or creates Orvano's own comment on a pull request with an
/// installation token narrowed to the one repository ID and <c>pull_requests: write</c>, revoked when the call ends. No
/// token or body reaches a log; failures map through <see cref="GitHubFailures"/>.
/// </summary>
internal sealed class GitHubPullRequests(GitHubApp app) : IGitHubPullRequests
{
    /// <summary>GitHub takes at most 65,536 characters; Orvano's own comments stay far below.</summary>
    public const int MaxBodyLength = 60_000;

    public async Task<long> UpsertCommentAsync(GitHubRepositoryRef repository, int number, long? commentId, string body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        if (body.Length > MaxBodyLength)
        {
            throw new ArgumentException("The comment is longer than GitHub takes.", nameof(body));
        }

        if (!RepositoryName.TryParse(repository.FullName, out _, out _))
        {
            throw new GitHubSourceException(GitHubSourceFailure.NotFound, "That is not an owner/name repository.");
        }

        var row = await app.RequireAsync(cancellationToken).ConfigureAwait(false);
        var json = "{\"body\":" + JsonSerializer.Serialize(body, GitHubJsonContext.Default.String) + "}";
        return await app.WithTokenAsync(row, repository.InstallationId, GitHubApp.PullRequestsOf(repository.RepositoryId), async token =>
        {
            if (commentId is { } existing)
            {
                var edit = await app.Client.SendAsync(GitHubOperations.EditComment, HttpMethod.Patch,
                    $"repos/{repository.FullName}/issues/comments/{existing.ToString(CultureInfo.InvariantCulture)}", token, json, cancellationToken).ConfigureAwait(false);
                if (edit.Status == 200)
                {
                    return IdOf(edit) ?? existing;
                }

                if (edit.Status != 404 || GitHubFailures.IsRateLimit(edit))
                {
                    throw GitHubFailures.For(GitHubOperations.EditComment, edit, token, repositoryEndpoint: true);
                }
            }

            var create = await app.Client.SendAsync(GitHubOperations.CreateComment, HttpMethod.Post,
                $"repos/{repository.FullName}/issues/{number.ToString(CultureInfo.InvariantCulture)}/comments", token, json, cancellationToken).ConfigureAwait(false);
            if (create.Status != 201)
            {
                throw GitHubFailures.For(GitHubOperations.CreateComment, create, token, repositoryEndpoint: true);
            }

            return IdOf(create) ?? throw new GitHubSourceException(GitHubSourceFailure.Unavailable, "GitHub's comment answer had no ID.");
        }, cancellationToken).ConfigureAwait(false);
    }

    private static long? IdOf(GitHubReply reply) => GitHubSource.PositiveLong(reply.Json, "id");
}
