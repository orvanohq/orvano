using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.GitHub.Client;
using Orvano.Modules.GitHub.Webhooks;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.GitHub.App;

/// <summary>Names the logger of the callback.</summary>
internal sealed class CallbackEndpointLog;

/// <summary>
/// <c>GET /github/app/callback</c> (spec 0066, AC-3): where GitHub sends the browser back after it made the App. Outside
/// <c>/v1</c> and the contract, so no <c>/v1</c> stage acts on it. The state is single use, bound to the browser by the
/// <c>__Host-orvano_github_flow</c> cookie and to an account that must still be an admin; no call to GitHub happens before
/// those checks pass. Neither the code nor the state reaches a log, event, audit row or trace.
/// </summary>
internal static partial class CallbackEndpoint
{
    public const string Path = "/github/app/callback";

    public const string StateInvalid = "state_invalid";

    public const string AppExists = "app_exists";

    public const string ExchangeFailed = "exchange_failed";

    public static void Map(IEndpointRouteBuilder root) =>
        root.MapGet(Path, HandleAsync).WithDisplayName("GitHub App callback").ServedOnConsoleHost();

    private static async Task HandleAsync(
        HttpContext context,
        NpgsqlDataSource database,
        GitHubApp github,
        GitHubLimiters limiters,
        IMembershipDirectory memberships,
        ISecretProtector secrets,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        TenantContextHolder tenant,
        PublicUrl publicUrl,
        IOptions<GitHubOptions> options,
        TimeProvider time,
        ILogger<CallbackEndpointLog> logger)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (!limiters.Callback.Allows(context.Connection.RemoteIpAddress, out var wait))
        {
            await ProblemWriter.For(context).WriteAsync(context, GitHubErrors.TooManyRequests, "Too many callback requests from this address.", null, null,
                new Dictionary<string, string> { ["Retry-After"] = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture) }).ConfigureAwait(false);
            return;
        }

        var cookie = context.Request.Cookies[ManifestFlow.CookieName];
        context.Response.Cookies.Delete(ManifestFlow.CookieName, new CookieOptions { Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/" });
        string outcome;
        try
        {
            outcome = await FinishAsync(context, cookie, database, github, memberships, secrets, outbox, audit, committer, tenant, options.Value, time, logger)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException || exception.InnerException is NpgsqlException or TimeoutException)
        {
            // The cookie is cleared and the state most likely taken, so opening this address again cannot finish it.
            await ProblemWriter.For(context).WriteAsync(context, PlatformErrors.ServiceUnavailable, "The server could not finish setting up the GitHub App.",
                "Start again in the console, under Instance settings. If GitHub made the App already, delete that unused one on GitHub.").ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = StatusCodes.Status303SeeOther;
        context.Response.Headers.Location = publicUrl.Console(outcome == "created" ? "/console/settings/?github=created" : "/console/settings/?github_error=" + outcome);
    }

    private static async Task<string> FinishAsync(HttpContext context, string? cookie, NpgsqlDataSource database, GitHubApp github, IMembershipDirectory memberships,
        ISecretProtector secrets, IOutboxWriter outbox, IAuditWriter audit, ChangeCommitter committer, TenantContextHolder tenant, GitHubOptions options,
        TimeProvider time, ILogger logger)
    {
        var query = context.Request.Query;
        var state = query["state"] is { Count: 1 } states ? states[0] : null;
        var code = query["code"] is { Count: 1 } codes ? codes[0] : null;
        if (!ManifestFlow.IsToken(state))
        {
            Log.Refused(logger, StateInvalid);
            return StateInvalid;
        }

        // Single use: the row is deleted before anything else is checked.
        var flow = await ManifestFlow.TakeAsync(database, ManifestFlow.Hash(state!), context.RequestAborted).ConfigureAwait(false);
        var now = time.GetUtcNow();
        if (flow is null || flow.ExpiresAt <= now || !ManifestFlow.IsToken(cookie)
            || !CryptographicOperations.FixedTimeEquals(ManifestFlow.Hash(cookie!), flow.NonceHash))
        {
            Log.Refused(logger, StateInvalid);
            return StateInvalid;
        }

        var membership = await memberships.FindByAccountAsync(AccountId.From(flow.AccountId), context.RequestAborted).ConfigureAwait(false);
        if (membership is null || membership.Role != ApiRoles.Admin)
        {
            Log.Refused(logger, StateInvalid);
            return StateInvalid;
        }

        if (await github.FindAsync(context.RequestAborted).ConfigureAwait(false) is not null)
        {
            Log.Refused(logger, AppExists);
            return AppExists;
        }

        if (code is null || !CodePattern().IsMatch(code))
        {
            Log.Refused(logger, ExchangeFailed);
            return ExchangeFailed;
        }

        Conversion? conversion;
        try
        {
            var reply = await github.Client.SendAsync(GitHubOperations.ManifestConversion, HttpMethod.Post, $"app-manifests/{code}/conversions", null, null,
                context.RequestAborted).ConfigureAwait(false);
            conversion = reply.Status == 201 ? Conversion.Read(reply.Json, options, flow) : null;
        }
        catch (GitHubSourceException)
        {
            conversion = null;
        }

        if (conversion is null)
        {
            Log.Refused(logger, ExchangeFailed);
            return ExchangeFailed;
        }

        var context_ = AppRow.SecretContextOf(conversion.AppId);
        var privateKey = await secrets.ProtectAsync(SecretScope.Instance, AppRow.PrivateKeyPurpose, new SecretValue(conversion.Pem), context_, context.RequestAborted)
            .ConfigureAwait(false);
        var webhookSecret = await secrets.ProtectAsync(SecretScope.Instance, AppRow.WebhookSecretPurpose, new SecretValue(conversion.WebhookSecret), context_,
            context.RequestAborted).ConfigureAwait(false);
        var clientSecret = await secrets.ProtectAsync(SecretScope.Instance, AppRow.ClientSecretPurpose, new SecretValue(conversion.ClientSecret), context_,
            context.RequestAborted).ConfigureAwait(false);
        var row = new AppRow(conversion.AppId, conversion.Slug, conversion.Name, conversion.Owner, conversion.OwnerType, conversion.HtmlUrl, conversion.ClientId,
            privateKey, webhookSecret, clientSecret, now, flow.AccountId);

        tenant.Set(new Actor(ActorType.Account, flow.AccountId, null), membership.OrganizationId);
        await using var connection = await database.OpenConnectionAsync(context.RequestAborted).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(context.RequestAborted).ConfigureAwait(false);
        if (!await AppStore.InsertAsync(connection, transaction, row, context.RequestAborted).ConfigureAwait(false))
        {
            Log.Refused(logger, AppExists);
            return AppExists;
        }

        await outbox.WriteAsync(connection, transaction, GitHubAppChanged.Created, null, null, null,
            new GitHubAppChanged(row.AppId, row.Slug, row.Owner, row.OwnerType), now, context.RequestAborted).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(GitHubAppChanged.CreatedType, "github_app", row.AppId.ToString(CultureInfo.InvariantCulture),
            AuditDiff.Of(null, [("slug", row.Slug), ("owner", row.Owner)]), null, null, now), context.RequestAborted).ConfigureAwait(false);
        await committer.CommitAsync(transaction, context.RequestAborted).ConfigureAwait(false);
        Log.Created(logger, row.AppId, row.Slug);
        return "created";
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{1,128}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,99}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();

    /// <summary>GitHub's manifest conversion answer, checked (AC-3). <see cref="ToString"/> leaves the secrets out.</summary>
    private sealed record Conversion(long AppId, string Slug, string Name, string Owner, string OwnerType, string HtmlUrl, string ClientId, string Pem,
        string WebhookSecret, string ClientSecret)
    {
        public override string ToString() => $"Conversion {{ AppId = {AppId}, Slug = {Slug} }}";

        public static Conversion? Read(JsonElement? json, GitHubOptions options, ManifestFlowRow flow)
        {
            if (json is not { ValueKind: JsonValueKind.Object } body)
            {
                return null;
            }

            var id = Source.GitHubSource.PositiveLong(body, "id");
            var slug = String(body, "slug");
            var name = String(body, "name") ?? slug;
            var htmlUrl = String(body, "html_url");
            var clientId = String(body, "client_id");
            var clientSecret = String(body, "client_secret");
            var webhookSecret = String(body, "webhook_secret");
            var pem = String(body, "pem");
            string? owner = null;
            string? ownerType = null;
            if (body.TryGetProperty("owner", out var ownerJson) && ownerJson.ValueKind == JsonValueKind.Object)
            {
                owner = String(ownerJson, "login");
                ownerType = String(ownerJson, "type") switch
                {
                    "Organization" => "organization",
                    "User" => "user",
                    _ => null,
                };
            }

            if (id is null || slug is null || !SlugPattern().IsMatch(slug) || name is null || name.Length > 100 || owner is null || !Source.RepositoryName.IsLogin(owner)
                || ownerType is null || clientId is null || clientId.Length > 100 || !clientId.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
                || string.IsNullOrEmpty(clientSecret) || clientSecret.Length > 1024 || string.IsNullOrEmpty(webhookSecret) || webhookSecret.Length > 1024
                || !AppJwt.IsUsableKey(pem) || !IsWebUrl(htmlUrl, options))
            {
                return null;
            }

            if (flow.Owner == "organization" && (ownerType != "organization" || !string.Equals(owner, flow.Organization, StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            return new Conversion(id.Value, slug, name, owner, ownerType, htmlUrl!, clientId, pem!, webhookSecret, clientSecret);
        }

        private static string? String(JsonElement body, string property) =>
            body.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static bool IsWebUrl(string? url, GitHubOptions options) =>
            url is not null && url.Length <= 512 && Uri.TryCreate(url, UriKind.Absolute, out var parsed) && Uri.TryCreate(options.WebBase, UriKind.Absolute, out var web)
            && string.Equals(parsed.Host, web.Host, StringComparison.OrdinalIgnoreCase) && parsed.Scheme == web.Scheme && string.IsNullOrEmpty(parsed.UserInfo);
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Set up the GitHub App {AppId} ({Slug})")]
        public static partial void Created(ILogger logger, long appId, string slug);

        [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "Refused a GitHub App callback: {Reason}")]
        public static partial void Refused(ILogger logger, string reason);
    }
}
