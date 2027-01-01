using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Modules.GitHub.App;
using Orvano.Modules.GitHub.Client;
using Orvano.Wire.Paging;

namespace Orvano.Modules.GitHub.Installations;

/// <summary>
/// <c>/v1/github/installations</c> (spec 0066, AC-5): the App's installations and each one's repositories, read live from
/// GitHub and stored nowhere. A page holds at most 100; the cursor carries GitHub's page number, 1 to 1,000, and the
/// page size, since a page number means another place in the list at another size.
/// </summary>
internal static class InstallationEndpoints
{
    /// <summary>The most entries GitHub answers a page.</summary>
    public const int MaxPerPage = 100;

    /// <summary>The highest page number a cursor may name.</summary>
    public const int MaxPage = 1_000;

    public static void Map(RouteGroupBuilder installations)
    {
        installations.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("github_installation.list")
            .WithSummary("List the GitHub App's installations, live from GitHub.")
            .WithErrors(GitHubErrors.AppNotConfigured, GitHubErrors.RateLimited, GitHubErrors.Unavailable);

        installations.MapGet("/{installation}/repositories", ListRepositoriesAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("github_repository.list")
            .WithSummary("List the repositories one installation lets the GitHub App read, live from GitHub.")
            .WithErrors(GitHubErrors.AppNotConfigured, GitHubErrors.InstallationNotFound, GitHubErrors.RateLimited, GitHubErrors.Unavailable);
    }

    private static async Task<Results<Ok<Page<GitHubInstallation>>, ProblemResult>> ListAsync(PageRequest page, GitHubApp github, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        var (number, perPage) = PageOf(page);
        try
        {
            var app = await github.RequireAsync(cancellationToken).ConfigureAwait(false);
            var jwt = await github.JwtAsync(app, cancellationToken).ConfigureAwait(false);
            var reply = await github.Client.SendAsync(GitHubOperations.Installations, HttpMethod.Get,
                string.Create(CultureInfo.InvariantCulture, $"app/installations?per_page={perPage}&page={number}"), jwt, null, cancellationToken).ConfigureAwait(false);
            if (reply.Status != 200)
            {
                throw GitHubFailures.For(GitHubOperations.Installations, reply, jwt, repositoryEndpoint: false);
            }

            if (reply.Json is not { ValueKind: JsonValueKind.Array } list)
            {
                throw new GitHubSourceException(GitHubSourceFailure.Unavailable, "GitHub's installations answer was not a list.");
            }

            var rows = new List<GitHubInstallation>();
            var seen = 0;
            foreach (var item in list.EnumerateArray())
            {
                seen++;
                var id = Source.GitHubSource.PositiveLong(item, "id");
                if (id is null || item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("account", out var account) || account.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var login = String(account, "login") ?? "";
                var type = String(account, "type") == "Organization" ? "organization" : "user";
                var selection = String(item, "repository_selection") == "selected" ? "selected" : "all";
                rows.Add(new GitHubInstallation(id.Value, login, type, selection, String(item, "html_url") ?? "", PullRequestComments(item)));
            }

            return TypedResults.Ok(ToPage(page, rows, seen >= perPage, number, perPage));
        }
        catch (GitHubSourceException exception)
        {
            return GitHubProblems.From(exception);
        }
    }

    private static async Task<Results<Ok<Page<GitHubRepository>>, ProblemResult>> ListRepositoriesAsync(
        [FromRoute(Name = "installation")] long installation,
        PageRequest page,
        GitHubApp github,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        var (number, perPage) = PageOf(page);
        if (installation <= 0)
        {
            return GitHubErrors.InstallationNotFound.Problem("The GitHub App has no installation with that ID.");
        }

        try
        {
            var app = await github.RequireAsync(cancellationToken).ConfigureAwait(false);
            return await github.WithTokenAsync(app, installation, GitHubApp.MetadataOnly, async token =>
            {
                var reply = await github.Client.SendAsync(GitHubOperations.InstallationRepositories, HttpMethod.Get,
                    string.Create(CultureInfo.InvariantCulture, $"installation/repositories?per_page={perPage}&page={number}"), token, null, cancellationToken)
                    .ConfigureAwait(false);
                if (reply.Status != 200)
                {
                    throw GitHubFailures.For(GitHubOperations.InstallationRepositories, reply, token, repositoryEndpoint: false);
                }

                if (reply.Json is not { ValueKind: JsonValueKind.Object } body || !body.TryGetProperty("repositories", out var list)
                    || list.ValueKind != JsonValueKind.Array)
                {
                    throw new GitHubSourceException(GitHubSourceFailure.Unavailable, "GitHub's repositories answer was not a list.");
                }

                var rows = new List<GitHubRepository>();
                var seen = 0;
                foreach (var item in list.EnumerateArray())
                {
                    seen++;
                    var id = Source.GitHubSource.PositiveLong(item, "id");
                    var fullName = item.ValueKind == JsonValueKind.Object ? String(item, "full_name") : null;
                    if (id is null || fullName is null)
                    {
                        continue;
                    }

                    var isPrivate = item.TryGetProperty("private", out var p) && p.ValueKind == JsonValueKind.True;
                    rows.Add(new GitHubRepository(id.Value, fullName, String(item, "default_branch") ?? "", isPrivate, String(item, "html_url") ?? ""));
                }

                return (Results<Ok<Page<GitHubRepository>>, ProblemResult>)TypedResults.Ok(ToPage(page, rows, seen >= perPage, number, perPage));
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubSourceException exception)
        {
            // The token request names the installation: GitHub's 404 there is an unknown installation.
            return GitHubProblems.From(exception, GitHubErrors.InstallationNotFound, "The GitHub App has no installation with that ID.");
        }
    }

    /// <summary>
    /// The page number and the page size, at most <see cref="MaxPerPage"/>: the cursor's, whatever <c>limit</c> says now;
    /// the first page, and a cursor made before it held the size, take <c>limit</c>.
    /// </summary>
    private static (int Number, int PerPage) PageOf(PageRequest page)
    {
        var limit = Math.Min(page.Limit, MaxPerPage);
        if (page.After is null)
        {
            return (1, limit);
        }

        var keys = page.AfterKeys(page.After.Count == 1 ? 1 : 2)!;
        var number = Key(keys[0], 2, MaxPage);
        return (number, keys.Count == 1 ? limit : Key(keys[1], 1, MaxPerPage));
    }

    private static int Key(JsonElement key, int min, int max) =>
        key.ValueKind == JsonValueKind.Number && key.TryGetInt32(out var value) && value >= min && value <= max ? value : throw PageRequest.InvalidCursor();

    /// <summary>A page whose cursor names GitHub's next page, and this one's size, when GitHub filled this one.</summary>
    private static Page<T> ToPage<T>(PageRequest page, List<T> rows, bool full, int number, int perPage)
    {
        if (full && number < MaxPage && rows.Count > 0)
        {
            // ToPage sets the cursor only when it holds more than Limit rows: pad with the last row, which it drops.
            var padded = new List<T>(rows);
            while (padded.Count <= page.Limit)
            {
                padded.Add(rows[^1]);
            }

            var built = page.ToPage<T>(padded, _ => [number + 1, perPage]);
            return new Page<T>(rows, built.NextCursor);
        }

        return new Page<T>(rows, null);
    }

    /// <summary>Spec 0087, AC-12: the installation accepted <c>pull_requests: write</c> and the <c>pull_request</c> event.</summary>
    private static bool PullRequestComments(JsonElement item)
    {
        var write = item.TryGetProperty("permissions", out var permissions) && permissions.ValueKind == JsonValueKind.Object
            && permissions.TryGetProperty("pull_requests", out var value) && value.ValueKind == JsonValueKind.String && value.GetString() == "write";
        if (!write || !item.TryGetProperty("events", out var events) || events.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var name in events.EnumerateArray())
        {
            if (name.ValueKind == JsonValueKind.String && name.GetString() == "pull_request")
            {
                return true;
            }
        }

        return false;
    }

    private static string? String(JsonElement body, string property) =>
        body.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
