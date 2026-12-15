using System.Globalization;
using System.Text.Json;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.GitHub.Client;

namespace Orvano.Modules.GitHub.App;

/// <summary>
/// The App's credentials (spec 0066, AC-11): reads the one App row, signs a JWT with the private key opened only for that
/// signature, and gets installation tokens narrowed to what one operation needs, revoked when it ends. No token, JWT or
/// key is stored, cached or returned beyond the operation it serves.
/// </summary>
internal sealed class GitHubApp(NpgsqlDataSource database, ISecretProtector secrets, GitHubClient client, TimeProvider time)
{
    public GitHubClient Client => client;

    /// <summary>The App, or null.</summary>
    public Task<AppRow?> FindAsync(CancellationToken cancellationToken) => AppStore.ReadAsync(database, cancellationToken);

    /// <summary>The App, or <see cref="GitHubSourceFailure.NotConfigured"/>.</summary>
    public async Task<AppRow> RequireAsync(CancellationToken cancellationToken) =>
        await FindAsync(cancellationToken).ConfigureAwait(false)
        ?? throw new GitHubSourceException(GitHubSourceFailure.NotConfigured, "This instance has no GitHub App.");

    /// <summary>A fresh JWT for <paramref name="app"/>.</summary>
    public async Task<GitHubAuth> JwtAsync(AppRow app, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(app);
        SecretValue pem;
        try
        {
            pem = await secrets.UnprotectAsync(SecretScope.Instance, AppRow.PrivateKeyPurpose, app.PrivateKey, app.SecretContext, cancellationToken).ConfigureAwait(false);
        }
        catch (SecretProtectionException)
        {
            throw new GitHubSourceException(GitHubSourceFailure.Unavailable, "The GitHub App's private key could not be opened.");
        }

        try
        {
            return GitHubAuth.Jwt(AppJwt.Create(pem.Reveal(), app.ClientId, time.GetUtcNow()));
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            throw new GitHubSourceException(GitHubSourceFailure.Unavailable, "The GitHub App's private key could not sign.");
        }
    }

    /// <summary>The webhook secret, opened for one check.</summary>
    public async Task<SecretValue> WebhookSecretAsync(AppRow app, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(app);
        return await secrets.UnprotectAsync(SecretScope.Instance, AppRow.WebhookSecretPurpose, app.WebhookSecret, app.SecretContext, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <paramref name="work"/> with an installation token narrowed by <paramref name="narrowing"/> (the access token
    /// request's body), then revokes the token, whatever <paramref name="work"/> did.
    /// </summary>
    public async Task<T> WithTokenAsync<T>(AppRow app, long installationId, string narrowing, Func<GitHubAuth, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(work);
        var token = await TokenAsync(app, installationId, narrowing, cancellationToken).ConfigureAwait(false);
        try
        {
            return await work(token).ConfigureAwait(false);
        }
        finally
        {
            await RevokeAsync(token).ConfigureAwait(false);
        }
    }

    /// <summary>The access token request body for reading one repository's contents.</summary>
    public static string ContentsOf(long repositoryId) =>
        string.Create(CultureInfo.InvariantCulture, $$$"""{"repository_ids":[{{{repositoryId}}}],"permissions":{"contents":"read"}}""");

    /// <summary>Spec 0087, AC-12: one repository ID and <c>pull_requests: write</c>, for Orvano's own comment.</summary>
    public static string PullRequestsOf(long repositoryId) =>
        string.Create(CultureInfo.InvariantCulture, $$$"""{"repository_ids":[{{{repositoryId}}}],"permissions":{"pull_requests":"write"}}""");

    /// <summary>The access token request body for reading one repository's metadata by name.</summary>
    public static string MetadataOf(string repositoryName) =>
        "{\"repositories\":[" + JsonSerializer.Serialize(repositoryName, GitHubJsonContext.Default.String) + "],\"permissions\":{\"metadata\":\"read\"}}";

    /// <summary>The access token request body for listing an installation's repositories.</summary>
    public const string MetadataOnly = """{"permissions":{"metadata":"read"}}""";

    private async Task<GitHubAuth> TokenAsync(AppRow app, long installationId, string narrowing, CancellationToken cancellationToken)
    {
        var jwt = await JwtAsync(app, cancellationToken).ConfigureAwait(false);
        var reply = await client.SendAsync(GitHubOperations.InstallationToken, HttpMethod.Post,
            string.Create(CultureInfo.InvariantCulture, $"app/installations/{installationId}/access_tokens"), jwt, narrowing, cancellationToken).ConfigureAwait(false);
        if (reply.Status != 201)
        {
            throw GitHubFailures.For(GitHubOperations.InstallationToken, reply, jwt, repositoryEndpoint: false, time);
        }

        if (reply.Json is not { ValueKind: JsonValueKind.Object } body || !body.TryGetProperty("token", out var token)
            || token.ValueKind != JsonValueKind.String || token.GetString() is not { Length: > 0 and <= 1024 } value)
        {
            throw new GitHubSourceException(GitHubSourceFailure.Unavailable, "GitHub's installation token answer had no token.");
        }

        return GitHubAuth.Token(value);
    }

    // Best effort (AC-11): a failed revoke leaves a token that expires within the hour by itself.
    private async Task RevokeAsync(GitHubAuth token)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.SendAsync(GitHubOperations.RevokeToken, HttpMethod.Delete, "installation/token", token, null, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is GitHubSourceException or OperationCanceledException)
        {
            // The client logged it.
        }
    }
}
