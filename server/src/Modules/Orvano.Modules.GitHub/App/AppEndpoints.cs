using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Modules.GitHub.Client;
using Orvano.Modules.GitHub.Reachability;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;

namespace Orvano.Modules.GitHub.App;

/// <summary>Names the logger of the App endpoints.</summary>
internal sealed class AppEndpointsLog;

/// <summary>
/// <c>/v1/github/app</c> (spec 0066, AC-2, AC-4, AC-12): start the manifest flow, read the App and how GitHub reaches the
/// instance, remove it, and ask GitHub for its newest deliveries. Instance level and management only; no agent mark.
/// </summary>
internal static partial class AppEndpoints
{
    public static void Map(RouteGroupBuilder app)
    {
        app.MapGet("", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .WithName("github_app.get")
            .WithSummary("Get the instance's GitHub App, its webhook URL, the last delivery received and whether GitHub could reach this instance. Never a key or secret.");

        app.MapPost("/manifest", StartAsync)
            .RequiresRole(ApiRole.Admin)
            .IgnoresIdempotencyKey()
            .WithName("github_app.start")
            .WithSummary("Start making the instance's GitHub App: answers the manifest and the GitHub URL the browser posts it to, valid for one hour.")
            .WithErrors(GitHubErrors.AppExists, GitHubErrors.PublicUrlUnreachable, AccessErrors.CsrfFailed);

        app.MapDelete("", DeleteAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("github_app.delete")
            .WithSummary("Remove the instance's GitHub App and its sealed keys. Function links stay; delete the App on GitHub too.")
            .WithErrors(GitHubErrors.AppNotConfigured, AccessErrors.CsrfFailed);

        app.MapGet("/deliveries", DeliveriesAsync)
            .RequiresRole(ApiRole.Admin)
            .WithName("github_app.deliveries")
            .WithSummary("Ask GitHub for the App's 10 newest webhook deliveries and whether any reached this instance.")
            .WithErrors(GitHubErrors.AppNotConfigured, GitHubErrors.RateLimited, GitHubErrors.Unavailable);
    }

    /// <summary>The App's info as answered, with its install and settings links.</summary>
    public static GitHubAppInfo Info(AppRow app, GitHubOptions options)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(options);
        var web = options.WebBase;
        var slug = Uri.EscapeDataString(app.Slug);
        var settings = app.IsOrganization
            ? $"{web}/organizations/{Uri.EscapeDataString(app.Owner)}/settings/apps/{slug}"
            : $"{web}/settings/apps/{slug}";
        return new GitHubAppInfo(app.AppId, app.Slug, app.Name, app.Owner, app.OwnerType, app.HtmlUrl, $"{web}/apps/{slug}/installations/new", settings, app.CreatedAt);
    }

    private static async Task<Ok<GitHubAppStatus>> GetAsync(NpgsqlDataSource database, PublicUrl publicUrl, PublicUrlCheck check, IOptions<GitHubOptions> options,
        CancellationToken cancellationToken)
    {
        var app = await AppStore.ReadAsync(database, cancellationToken).ConfigureAwait(false);
        var last = await AppStore.LastDeliveryAsync(database, cancellationToken).ConfigureAwait(false);
        var verdict = await check.CheckAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new GitHubAppStatus(app is null ? null : Info(app, options.Value), publicUrl.Origin + "/github/webhook", last,
            new GitHubPublicUrlCheck(verdict.Result, verdict.Reason)));
    }

    private static async Task<Results<Ok<GitHubManifest>, ProblemResult>> StartAsync(
        StartManifestRequest request,
        HttpContext context,
        NpgsqlDataSource database,
        ITenantContext tenant,
        PublicUrl publicUrl,
        PublicUrlCheck check,
        IOptions<GitHubOptions> options,
        IDryRunContext dryRun,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var settings = options.Value;
        var errors = new List<FieldError>();
        var owner = request.Owner;
        if (owner is not ("user" or "organization"))
        {
            errors.Add(new FieldError("body", "owner", "invalid", "owner must be user or organization."));
        }

        string? organization = null;
        if (owner == "organization")
        {
            if (!Source.RepositoryName.IsLogin(request.Organization))
            {
                errors.Add(new FieldError("body", "organization", "invalid", "organization must be the organization's GitHub login, such as acme."));
            }
            else
            {
                organization = request.Organization;
            }
        }
        else if (request.Organization is not null)
        {
            errors.Add(new FieldError("body", "organization", "invalid", "organization is only for owner organization."));
        }

        var name = request.Name;
        if (name is not null && (name.Length is < 1 or > ManifestFlow.MaxNameLength || name.Any(char.IsControl) || string.IsNullOrWhiteSpace(name)))
        {
            errors.Add(new FieldError("body", "name", "invalid", $"name must be 1 to {ManifestFlow.MaxNameLength} characters with no control character."));
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        if (await AppStore.ReadAsync(database, cancellationToken).ConfigureAwait(false) is not null)
        {
            return GitHubErrors.AppExists.Problem("This instance already has its GitHub App.");
        }

        var verdict = await check.CheckAsync(cancellationToken).ConfigureAwait(false);
        if (verdict.Result == PublicUrlVerdict.Unreachable && !settings.AllowLocal)
        {
            return GitHubErrors.PublicUrlUnreachable.Problem(verdict.Reason);
        }

        if (dryRun.Active)
        {
            return TypedResults.Ok(new GitHubManifest(null, null, null));
        }

        var origin = publicUrl.Origin;
        var state = ManifestFlow.NewToken();
        var nonce = ManifestFlow.NewToken();
        var now = time.GetUtcNow();
        var accountId = tenant.Actor.Id ?? throw new InvalidOperationException("The manifest flow needs an account caller.");
        await ManifestFlow.InsertAsync(database, ManifestFlow.Hash(state), ManifestFlow.Hash(nonce), accountId, owner!, organization, now, cancellationToken)
            .ConfigureAwait(false);
        context.Response.Cookies.Append(ManifestFlow.CookieName, nonce, new CookieOptions
        {
            Secure = true,
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = ManifestFlow.Lifetime,
        });
        context.Response.Headers.CacheControl = "no-store";
        var action = organization is null
            ? $"{settings.WebBase}/settings/apps/new?state={state}"
            : $"{settings.WebBase}/organizations/{Uri.EscapeDataString(organization)}/settings/apps/new?state={state}";
        return TypedResults.Ok(new GitHubManifest(action, ManifestFlow.Manifest(origin, publicUrl.ConsoleOrigin, name ?? ManifestFlow.DefaultName(origin)), now + ManifestFlow.Lifetime));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        NpgsqlDataSource database,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        ILogger<AppEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var app = await AppStore.ReadAsync(connection, transaction, cancellationToken, forUpdate: true).ConfigureAwait(false);
        if (app is null)
        {
            return GitHubErrors.AppNotConfigured.Problem("This instance has no GitHub App to remove.");
        }

        await AppStore.DeleteAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, GitHubAppChanged.Deleted, null, null, null,
            new GitHubAppChanged(app.AppId, app.Slug, app.Owner, app.OwnerType), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(GitHubAppChanged.DeletedType, "github_app", app.AppId.ToString(CultureInfo.InvariantCulture),
            AuditDiff.Of([("slug", app.Slug), ("owner", app.Owner)], null), null, null, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            Log.Removed(logger, app.AppId);
        }

        return ApiResults.NoContent();
    }

    private static async Task<Results<Ok<GitHubDeliveries>, ProblemResult>> DeliveriesAsync(NpgsqlDataSource database, GitHubApp github, CancellationToken cancellationToken)
    {
        try
        {
            var app = await github.RequireAsync(cancellationToken).ConfigureAwait(false);
            var jwt = await github.JwtAsync(app, cancellationToken).ConfigureAwait(false);
            var reply = await github.Client.SendAsync(GitHubOperations.HookDeliveries, HttpMethod.Get, "app/hook/deliveries?per_page=10", jwt, null, cancellationToken)
                .ConfigureAwait(false);
            if (reply.Status != 200)
            {
                throw GitHubFailures.For(GitHubOperations.HookDeliveries, reply, jwt, repositoryEndpoint: false);
            }

            if (reply.Json is not { ValueKind: JsonValueKind.Array } list)
            {
                throw new GitHubSourceException(GitHubSourceFailure.Unavailable, "GitHub's deliveries answer was not a list.");
            }

            var deliveries = new List<GitHubDelivery>();
            foreach (var item in list.EnumerateArray().Take(10))
            {
                if (item.ValueKind != JsonValueKind.Object
                    || !item.TryGetProperty("delivered_at", out var at) || at.ValueKind != JsonValueKind.String
                    || !DateTimeOffset.TryParse(at.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var deliveredAt))
                {
                    continue;
                }

                if (deliveredAt < app.CreatedAt)
                {
                    continue;
                }

                var @event = Text(item, "event", 64);
                var status = Text(item, "status", 200);
                var code = item.TryGetProperty("status_code", out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var value) ? value : 0;
                deliveries.Add(new GitHubDelivery(deliveredAt.ToUniversalTime(), @event, code, status));
            }

            bool? reachable = deliveries.Count == 0 ? null : deliveries.Any(d => d.StatusCode is >= 200 and < 300);
            var last = await AppStore.LastDeliveryAsync(database, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(new GitHubDeliveries(deliveries, reachable, last));
        }
        catch (GitHubSourceException exception)
        {
            return GitHubProblems.From(exception);
        }
    }

    private static string Text(JsonElement item, string property, int max)
    {
        var text = item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
        text = new string([.. text.Where(c => !char.IsControl(c))]);
        return text.Length > max ? text[..max] : text;
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Removed the GitHub App {AppId}")]
        public static partial void Removed(ILogger logger, long appId);
    }
}
