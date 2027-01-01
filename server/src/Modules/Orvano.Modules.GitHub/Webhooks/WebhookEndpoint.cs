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
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.GitHub.App;
using Orvano.Modules.GitHub.Persistence;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Json;

namespace Orvano.Modules.GitHub.Webhooks;

/// <summary>Names the logger of the webhook.</summary>
internal sealed class WebhookEndpointLog;

/// <summary>
/// <c>POST /github/webhook</c> (spec 0066, AC-6, AC-7): GitHub's deliveries. Outside <c>/v1</c> and the contract, with no
/// credential: the signature is its only authority. Size first, then the per address limit, the headers, the App, the
/// signature against the raw body; only then is the body parsed. One transaction records the delivery and routes a push
/// to every <see cref="IGitHubPushTarget"/>, and (spec 0087, AC-4) a branch deletion or a <c>pull_request</c> event to every
/// <see cref="IGitHubRefTarget"/>; a failure rolls both back so GitHub's redelivery is acted on.
/// </summary>
internal static partial class WebhookEndpoint
{
    public const string Path = "/github/webhook";

    public static void Map(IEndpointRouteBuilder root) =>
        root.MapPost(Path, HandleAsync).WithDisplayName("GitHub webhook");

    private static async Task HandleAsync(
        HttpContext context,
        NpgsqlDataSource database,
        GitHubApp github,
        GitHubLimiters limiters,
        IEnumerable<IGitHubPushTarget> targets,
        IEnumerable<IGitHubRefTarget> refTargets,
        TenantContextHolder tenant,
        GitHubMetrics metrics,
        IOptions<GitHubOptions> options,
        TimeProvider time,
        ILogger<WebhookEndpointLog> logger)
    {
        var settings = options.Value;
        var writer = ProblemWriter.For(context);
        var eventName = context.Request.Headers["X-GitHub-Event"] is { Count: 1 } events ? events[0] : null;
        var metricEvent = eventName ?? "other";
        if (context.Request.ContentLength is { } declared && declared > settings.MaxWebhookBytes)
        {
            metrics.Webhook(metricEvent, "too_large");
            await writer.WriteAsync(context, GitHubErrors.DeliveryTooLarge, "The delivery is larger than this server takes.").ConfigureAwait(false);
            return;
        }

        if (!limiters.Webhook.Allows(context.Connection.RemoteIpAddress, out var wait))
        {
            metrics.Webhook(metricEvent, "rate_limited");
            await writer.WriteAsync(context, GitHubErrors.TooManyRequests, "Too many deliveries from this address.", null, null,
                new Dictionary<string, string> { ["Retry-After"] = ((int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture) }).ConfigureAwait(false);
            return;
        }

        var body = await ReadBodyAsync(context.Request.Body, settings.MaxWebhookBytes, context.RequestAborted).ConfigureAwait(false);
        if (body is null)
        {
            metrics.Webhook(metricEvent, "too_large");
            await writer.WriteAsync(context, GitHubErrors.DeliveryTooLarge, "The delivery is larger than this server takes.").ConfigureAwait(false);
            return;
        }

        var deliveryHeader = context.Request.Headers["X-GitHub-Delivery"] is { Count: 1 } deliveries ? deliveries[0] : null;
        var signature = context.Request.Headers["X-Hub-Signature-256"] is { Count: 1 } signatures ? signatures[0] : null;
        if (eventName is null || !EventPattern().IsMatch(eventName) || !Guid.TryParseExact(deliveryHeader, "D", out var deliveryId)
            || !WebhookSignature.IsWellFormed(signature))
        {
            metrics.Webhook(eventName is null || !EventPattern().IsMatch(eventName) ? "other" : eventName, "invalid");
            await writer.WriteAsync(context, GitHubErrors.DeliveryInvalid, "The delivery lacks a valid X-GitHub-Event, X-GitHub-Delivery or X-Hub-Signature-256 header.")
                .ConfigureAwait(false);
            return;
        }

        try
        {
            await HandleVerifiedAsync(context, writer, eventName, deliveryId, signature!, body, database, github, new Targets(targets, refTargets), tenant, metrics, settings,
                    time, logger)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException || exception.InnerException is NpgsqlException or TimeoutException)
        {
            metrics.Webhook(eventName, "failed");
            await writer.WriteAsync(context, PlatformErrors.ServiceUnavailable, "The server cannot take the delivery right now. GitHub may redeliver it.").ConfigureAwait(false);
        }
    }

    private static async Task HandleVerifiedAsync(HttpContext context, ProblemWriter writer, string eventName, Guid deliveryId, string signature, byte[] body,
        NpgsqlDataSource database, GitHubApp github, Targets targets, TenantContextHolder tenant, GitHubMetrics metrics,
        GitHubOptions settings, TimeProvider time, ILogger logger)
    {
        var app = await github.FindAsync(context.RequestAborted).ConfigureAwait(false);
        if (app is null)
        {
            metrics.Webhook(eventName, "not_configured");
            await writer.WriteAsync(context, GitHubErrors.AppNotConfigured, "This instance has no GitHub App, so it takes no deliveries.").ConfigureAwait(false);
            return;
        }

        SecretValue secret;
        try
        {
            secret = await github.WebhookSecretAsync(app, context.RequestAborted).ConfigureAwait(false);
        }
        catch (SecretProtectionException)
        {
            metrics.Webhook(eventName, "failed");
            Log.SecretUnreadable(logger);
            await writer.WriteAsync(context, GitHubErrors.Unavailable, "The GitHub App's webhook secret could not be opened.").ConfigureAwait(false);
            return;
        }

        var target = context.Request.Headers["X-GitHub-Hook-Installation-Target-ID"] is { Count: > 0 } targetIds ? targetIds[0] : null;
        if (!WebhookSignature.Matches(signature, body, secret.Reveal())
            || (target is not null && target != app.AppId.ToString(CultureInfo.InvariantCulture)))
        {
            metrics.Webhook(eventName, "signature_invalid");
            await writer.WriteAsync(context, GitHubErrors.SignatureInvalid, "The delivery's signature does not check out.").ConfigureAwait(false);
            return;
        }

        JsonElement payload;
        try
        {
            using var document = JsonText.Parse(body, new JsonDocumentOptions { MaxDepth = 64 });
            payload = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            metrics.Webhook(eventName, "invalid");
            await writer.WriteAsync(context, GitHubErrors.DeliveryInvalid, "The delivery's body is not JSON.").ConfigureAwait(false);
            return;
        }

        // The signature covers the body only, so the unsigned event header has to fit it (spec 0101, AC-15).
        if (!WebhookBody.Fits(eventName, payload))
        {
            metrics.Webhook(eventName, "invalid");
            await writer.WriteAsync(context, GitHubErrors.DeliveryInvalid, "The delivery's body is not that of its X-GitHub-Event.").ConfigureAwait(false);
            return;
        }

        tenant.Set(Actor.System);
        var receivedAt = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(context.RequestAborted).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(context.RequestAborted).ConfigureAwait(false);
        if (!await RecordAsync(connection, transaction, deliveryId, eventName, SHA256.HashData(body), receivedAt, context.RequestAborted).ConfigureAwait(false))
        {
            await transaction.RollbackAsync(context.RequestAborted).ConfigureAwait(false);
            metrics.Webhook(eventName, "duplicate");
            await AnswerAsync(context, StatusCodes.Status200OK, "duplicate").ConfigureAwait(false);
            return;
        }

        if (eventName == "ping")
        {
            await transaction.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            metrics.Webhook(eventName, "accepted");
            await AnswerAsync(context, StatusCodes.Status200OK, "ok").ConfigureAwait(false);
            return;
        }

        if (eventName == "push" && RefParser.IsDeletion(payload))
        {
            var deletionReading = RefParser.ReadBranchDeletion(payload, deliveryId, receivedAt, settings.MaxPushAge);
            if (deletionReading.Deletion is not { } deletion)
            {
                await IgnoreAsync(context, transaction, metrics, eventName, deletionReading.Outcome).ConfigureAwait(false);
                return;
            }

            await RouteAsync(context, writer, transaction, metrics, eventName, deletionReading.Outcome, deletion.RepositoryId, logger,
                async () =>
                {
                    var n = 0;
                    foreach (var target in targets.Refs)
                    {
                        n += await target.BranchDeletedAsync(connection, transaction, deletion, context.RequestAborted).ConfigureAwait(false);
                    }

                    return n;
                }).ConfigureAwait(false);
            return;
        }

        if (eventName == "pull_request")
        {
            var pullReading = RefParser.ReadPullRequest(payload, deliveryId, receivedAt, settings.MaxPushAge);
            if (pullReading.PullRequest is not { } pullRequest)
            {
                await IgnoreAsync(context, transaction, metrics, eventName, pullReading.Outcome).ConfigureAwait(false);
                return;
            }

            await RouteAsync(context, writer, transaction, metrics, eventName, pullReading.Outcome, pullRequest.RepositoryId, logger,
                async () =>
                {
                    var n = 0;
                    foreach (var target in targets.Refs)
                    {
                        n += await target.PullRequestAsync(connection, transaction, pullRequest, context.RequestAborted).ConfigureAwait(false);
                    }

                    return n;
                }).ConfigureAwait(false);
            return;
        }

        if (eventName != "push")
        {
            await IgnoreAsync(context, transaction, metrics, eventName, "ignored").ConfigureAwait(false);
            return;
        }

        var reading = PushParser.Read(payload, deliveryId, receivedAt, settings.MaxPushAge);
        if (reading.Push is not { } push)
        {
            await IgnoreAsync(context, transaction, metrics, eventName, reading.Outcome).ConfigureAwait(false);
            return;
        }

        await RouteAsync(context, writer, transaction, metrics, eventName, "accepted", push.RepositoryId, logger,
            async () =>
            {
                var n = 0;
                foreach (var pushTarget in targets.Pushes)
                {
                    n += await pushTarget.QueueAsync(connection, transaction, push, context.RequestAborted).ConfigureAwait(false);
                }

                return n;
            }).ConfigureAwait(false);
    }

    /// <summary>Commits the recorded delivery and answers <c>202</c> <c>ignored</c>.</summary>
    private static async Task IgnoreAsync(HttpContext context, NpgsqlTransaction transaction, GitHubMetrics metrics, string eventName, string outcome)
    {
        await transaction.CommitAsync(context.RequestAborted).ConfigureAwait(false);
        metrics.Webhook(eventName, outcome);
        await AnswerAsync(context, StatusCodes.Status202Accepted, "ignored").ConfigureAwait(false);
    }

    /// <summary>Runs the targets in the delivery's transaction; a target that throws rolls the delivery back.</summary>
    private static async Task RouteAsync(HttpContext context, ProblemWriter writer, NpgsqlTransaction transaction, GitHubMetrics metrics,
        string eventName, string outcome, long repositoryId, ILogger logger, Func<Task<int>> route)
    {
        int queued;
        try
        {
            queued = await route().ConfigureAwait(false);
            await transaction.CommitAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException
            && !(exception is NpgsqlException or TimeoutException || exception.InnerException is NpgsqlException or TimeoutException))
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            metrics.Webhook(eventName, "failed");
            Log.RoutingFailed(logger, eventName, repositoryId, exception.GetType().Name);
            await writer.WriteAsync(context, GitHubErrors.DeliveryFailed, "The delivery could not be routed; nothing from it was kept.").ConfigureAwait(false);
            return;
        }

        metrics.Webhook(eventName, outcome);
        Log.Accepted(logger, eventName, repositoryId, queued);
        await AnswerAsync(context, StatusCodes.Status202Accepted, "accepted", queued).ConfigureAwait(false);
    }

    /// <summary>The targets a verified delivery may reach.</summary>
    private sealed record Targets(IEnumerable<IGitHubPushTarget> Pushes, IEnumerable<IGitHubRefTarget> Refs);

    /// <summary>Records the delivery ID and its signed body; false when either was already recorded.</summary>
    private static async Task<bool> RecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid deliveryId, string eventName, byte[] bodyHash,
        DateTimeOffset receivedAt, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO github.deliveries (delivery_id, event, body_hash, received_at) VALUES ($1, $2, $3, $4)
            ON CONFLICT DO NOTHING
            """, connection, transaction)
        {
            Parameters = { GitHubSql.Uuid(deliveryId), GitHubSql.Text(eventName), GitHubSql.Bytes(bodyHash), GitHubSql.Time(receivedAt) },
        };
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }

    /// <summary>Reads at most <paramref name="max"/> bytes; null when the body is longer.</summary>
    private static async Task<byte[]?> ReadBodyAsync(Stream body, long max, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16_384];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > max)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static async Task AnswerAsync(HttpContext context, int status, string text, int? queued = null)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = "no-store";
        var json = queued is { } n
            ? string.Create(CultureInfo.InvariantCulture, $$"""{"status":"{{text}}","queued":{{n}}}""")
            : $$"""{"status":"{{text}}"}""";
        await context.Response.WriteAsync(json, context.RequestAborted).ConfigureAwait(false);
    }

    [GeneratedRegex("^[a-z_]{1,64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex EventPattern();

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "GitHub {Event} for repository {RepositoryId} queued {Queued} jobs")]
        public static partial void Accepted(ILogger logger, string @event, long repositoryId, int queued);

        [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "Routing a GitHub {Event} for repository {RepositoryId} failed ({Kind}); rolled back")]
        public static partial void RoutingFailed(ILogger logger, string @event, long repositoryId, string kind);

        [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "The GitHub App's webhook secret could not be opened")]
        public static partial void SecretUnreadable(ILogger logger);
    }
}
