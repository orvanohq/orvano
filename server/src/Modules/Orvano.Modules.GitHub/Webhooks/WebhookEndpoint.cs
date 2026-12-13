using System.Globalization;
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

namespace Orvano.Modules.GitHub.Webhooks;

/// <summary>Names the logger of the webhook.</summary>
internal sealed class WebhookEndpointLog;

/// <summary>
/// <c>POST /github/webhook</c> (spec 0066, AC-6, AC-7): GitHub's deliveries. Outside <c>/v1</c> and the contract, with no
/// credential: the signature is its only authority. Size first, then the per address limit, the headers, the App, the
/// signature against the raw body; only then is the body parsed. One transaction records the delivery and routes a push
/// to every <see cref="IGitHubPushTarget"/>; a failure rolls both back so GitHub's redelivery is acted on.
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
            await HandleVerifiedAsync(context, writer, eventName, deliveryId, signature!, body, database, github, targets, tenant, metrics, settings, time, logger)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException || exception.InnerException is NpgsqlException or TimeoutException)
        {
            metrics.Webhook(eventName, "failed");
            await writer.WriteAsync(context, PlatformErrors.ServiceUnavailable, "The server cannot take the delivery right now. GitHub may redeliver it.").ConfigureAwait(false);
        }
    }

    private static async Task HandleVerifiedAsync(HttpContext context, ProblemWriter writer, string eventName, Guid deliveryId, string signature, byte[] body,
        NpgsqlDataSource database, GitHubApp github, IEnumerable<IGitHubPushTarget> targets, TenantContextHolder tenant, GitHubMetrics metrics,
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
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 64 });
            payload = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            metrics.Webhook(eventName, "invalid");
            await writer.WriteAsync(context, GitHubErrors.DeliveryInvalid, "The delivery's body is not JSON.").ConfigureAwait(false);
            return;
        }

        tenant.Set(Actor.System);
        var receivedAt = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(context.RequestAborted).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(context.RequestAborted).ConfigureAwait(false);
        if (!await RecordAsync(connection, transaction, deliveryId, eventName, receivedAt, context.RequestAborted).ConfigureAwait(false))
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

        if (eventName != "push")
        {
            await transaction.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            metrics.Webhook(eventName, "ignored");
            await AnswerAsync(context, StatusCodes.Status202Accepted, "ignored").ConfigureAwait(false);
            return;
        }

        var reading = PushParser.Read(payload, deliveryId, receivedAt, settings.MaxPushAge);
        if (reading.Push is not { } push)
        {
            await transaction.CommitAsync(context.RequestAborted).ConfigureAwait(false);
            metrics.Webhook(eventName, reading.Outcome);
            await AnswerAsync(context, StatusCodes.Status202Accepted, "ignored").ConfigureAwait(false);
            return;
        }

        int queued;
        try
        {
            queued = 0;
            foreach (var pushTarget in targets)
            {
                queued += await pushTarget.QueueAsync(connection, transaction, push, context.RequestAborted).ConfigureAwait(false);
            }

            await transaction.CommitAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException
            && !(exception is NpgsqlException or TimeoutException || exception.InnerException is NpgsqlException or TimeoutException))
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            metrics.Webhook(eventName, "failed");
            Log.RoutingFailed(logger, push.RepositoryId, exception.GetType().Name);
            await writer.WriteAsync(context, GitHubErrors.DeliveryFailed, "The push could not be routed; nothing from it was kept.").ConfigureAwait(false);
            return;
        }

        metrics.Webhook(eventName, "accepted");
        Log.Accepted(logger, push.RepositoryId, queued);
        await AnswerAsync(context, StatusCodes.Status202Accepted, "accepted", queued).ConfigureAwait(false);
    }

    /// <summary>Records the delivery ID; false when it was already recorded.</summary>
    private static async Task<bool> RecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid deliveryId, string eventName, DateTimeOffset receivedAt,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO github.deliveries (delivery_id, event, received_at) VALUES ($1, $2, $3)
            ON CONFLICT (delivery_id) DO NOTHING
            """, connection, transaction)
        {
            Parameters = { GitHubSql.Uuid(deliveryId), GitHubSql.Text(eventName), GitHubSql.Time(receivedAt) },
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

    [GeneratedRegex("^[a-z_]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex EventPattern();

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "GitHub push for repository {RepositoryId} queued {Queued} deploys")]
        public static partial void Accepted(ILogger logger, long repositoryId, int queued);

        [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "Routing a GitHub push for repository {RepositoryId} failed ({Kind}); rolled back")]
        public static partial void RoutingFailed(ILogger logger, long repositoryId, string kind);

        [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "The GitHub App's webhook secret could not be opened")]
        public static partial void SecretUnreadable(ILogger logger);
    }
}
