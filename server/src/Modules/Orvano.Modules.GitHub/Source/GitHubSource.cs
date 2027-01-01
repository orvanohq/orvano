using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orvano.Contracts;
using Orvano.Modules.GitHub.App;
using Orvano.Modules.GitHub.Client;

namespace Orvano.Modules.GitHub.Source;

/// <summary>
/// <see cref="IGitHubSource"/> (spec 0066, AC-1, AC-11): a repository's installation and ID by name (the App's JWT, then a
/// <c>metadata: read</c> token for that one repository), a branch head and a commit's archive (a <c>contents: read</c>
/// token for that one repository ID). Every token is revoked when its call ends.
/// </summary>
internal sealed partial class GitHubSource(GitHubApp app) : IGitHubSource
{
    public async Task<GitHubRepositoryRef> FindRepositoryAsync(string fullName, CancellationToken cancellationToken)
    {
        if (!RepositoryName.TryParse(fullName, out var owner, out var name))
        {
            throw new GitHubSourceException(GitHubSourceFailure.NotFound, "That is not an owner/name repository.");
        }

        var row = await app.RequireAsync(cancellationToken).ConfigureAwait(false);
        var jwt = await app.JwtAsync(row, cancellationToken).ConfigureAwait(false);
        var path = $"repos/{owner}/{name}";
        var installation = await app.Client.SendAsync(GitHubOperations.RepositoryInstallation, HttpMethod.Get, path + "/installation", jwt, null, cancellationToken)
            .ConfigureAwait(false);
        if (installation.Status != 200)
        {
            throw GitHubFailures.For(GitHubOperations.RepositoryInstallation, installation, jwt, repositoryEndpoint: true);
        }

        var installationId = PositiveLong(installation.Json, "id")
            ?? throw new GitHubSourceException(GitHubSourceFailure.Unavailable, "GitHub's installation answer had no ID.");
        return await app.WithTokenAsync(row, installationId, GitHubApp.MetadataOf(name), async token =>
        {
            var repository = await app.Client.SendAsync(GitHubOperations.Repository, HttpMethod.Get, path, token, null, cancellationToken).ConfigureAwait(false);
            if (repository.Status != 200)
            {
                throw GitHubFailures.For(GitHubOperations.Repository, repository, token, repositoryEndpoint: true);
            }

            var id = PositiveLong(repository.Json, "id");
            var canonical = repository.Json is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("full_name", out var full)
                && full.ValueKind == JsonValueKind.String ? full.GetString() : null;
            if (id is null || !RepositoryName.TryParse(canonical, out _, out _))
            {
                throw new GitHubSourceException(GitHubSourceFailure.Unavailable, "GitHub's repository answer had no ID or name.");
            }

            return new GitHubRepositoryRef(installationId, id.Value, canonical!);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> ResolveHeadAsync(GitHubRepositoryRef repository, string branch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(branch);
        var row = await app.RequireAsync(cancellationToken).ConfigureAwait(false);
        return await app.WithTokenAsync(row, repository.InstallationId, GitHubApp.ContentsOf(repository.RepositoryId), async token =>
        {
            // "heads/" names a branch only: a bare name also finds a tag or a commit.
            var reply = await app.Client.SendAsync(GitHubOperations.BranchHead, HttpMethod.Get, $"repos/{repository.FullName}/commits/heads/{EscapeRef(branch)}", token, null,
                cancellationToken, accept: "application/vnd.github.sha").ConfigureAwait(false);
            if (reply.Status is 404 or 409 or 422)
            {
                // No such branch, or an empty repository.
                return null;
            }

            if (reply.Status != 200)
            {
                throw GitHubFailures.For(GitHubOperations.BranchHead, reply, token, repositoryEndpoint: true);
            }

            var sha = reply.Text?.Trim();
            return sha is not null && CommitPattern().IsMatch(sha)
                ? sha
                : throw new GitHubSourceException(GitHubSourceFailure.Unavailable, "GitHub's branch head answer was not a commit.");
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> DownloadArchiveAsync(GitHubRepositoryRef repository, string commit, Stream output, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(output);
        if (!CommitPattern().IsMatch(commit ?? ""))
        {
            throw new GitHubSourceException(GitHubSourceFailure.NotFound, "That is not a commit.");
        }

        var row = await app.RequireAsync(cancellationToken).ConfigureAwait(false);
        return await app.WithTokenAsync(row, repository.InstallationId, GitHubApp.ContentsOf(repository.RepositoryId), token =>
            app.Client.DownloadAsync(GitHubOperations.Archive, $"repos/{repository.FullName}/tarball/{commit}", token, output, maxBytes, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A branch name as a path: each segment escaped, the slashes kept.</summary>
    public static string EscapeRef(string branch) => string.Join('/', branch.Split('/').Select(Uri.EscapeDataString));

    public static long? PositiveLong(JsonElement? json, string property) =>
        json is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt64(out var number) && number > 0 ? number : null;

    [GeneratedRegex("^[0-9a-f]{40}\\z", RegexOptions.CultureInvariant)]
    public static partial Regex CommitPattern();
}

/// <summary>A GitHub repository's <c>owner/name</c> (spec 0066, AC-8).</summary>
internal static partial class RepositoryName
{
    public static bool TryParse(string? text, out string owner, out string name)
    {
        owner = "";
        name = "";
        if (text is null || text.Length > 140)
        {
            return false;
        }

        var slash = text.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || slash != text.LastIndexOf('/'))
        {
            return false;
        }

        var o = text[..slash];
        var n = text[(slash + 1)..];
        if (!OwnerPattern().IsMatch(o) || !NamePattern().IsMatch(n) || n is "." or "..")
        {
            return false;
        }

        owner = o;
        name = n;
        return true;
    }

    /// <summary>A GitHub login: letters, digits and single hyphens, 1 to 39 characters, not starting or ending with a hyphen.</summary>
    public static bool IsLogin(string? text) => text is not null && OwnerPattern().IsMatch(text);

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex OwnerPattern();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    /// <summary>Formats a number for a path.</summary>
    public static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);
}
