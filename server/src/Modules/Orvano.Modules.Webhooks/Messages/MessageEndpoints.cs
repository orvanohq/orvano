using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Permissions;
using Orvano.Modules.Webhooks.Delivery;
using Orvano.Modules.Webhooks.Endpoints;
using Orvano.Modules.Webhooks.Persistence;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Webhooks.Messages;

/// <summary>
/// The delivery log and its actions (spec 0058, "API surface"): list, get, replay, recover and send test, under
/// <c>/v1/webhooks/{webhook_id}</c>, <c>management</c>, in the project the <c>Orvano-Project</c> header names. Each
/// action locks the endpoint row first, writes its event and audit row, queues the endpoint's lane in the same
/// transaction and commits through <see cref="ChangeCommitter"/>, so a dry run changes and queues nothing.
/// </summary>
internal static class MessageEndpoints
{
    private const string ListTool = """
        List one webhook's delivery log, newest first, one page at a time (limit 1 to 200, default 50; pass next_cursor as cursor; status filters by pending, retrying, succeeded, failed or canceled). Each message has its status, how many tries it had, when the next is due and the latest try's status code, error and duration. Bodies are not listed.
        """;

    private const string ReplayTool = """
        Send one final message (succeeded, failed or canceled) of a webhook once more, now, with the same webhook-id and body, to the webhook's current URL. A replay is one try and is not retried. The webhook must be on.
        """;

    private const string TestTool = """
        Send a webhook a test event (type webhook.test, data {webhook_id}), signed like every delivery, once and never retried, also while the webhook is off. A webhook takes 10 test events an hour.
        """;

    /// <summary>The most messages one recover reopens.</summary>
    public const int MaxRecover = 1_000;

    private static readonly ErrorDefinition[] ProjectCodes = [ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound];

    public static void Map(RouteGroupBuilder webhooks)
    {
        webhooks.MapGet("/{webhook_id}/messages", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.WebhooksRead)
            .WithName("webhook_message.list")
            .WithSummary("List a webhook's messages, newest first, optionally of one status, each with its tries so far.")
            .WithErrors([.. ProjectCodes, WebhooksErrors.NotFound])
            .McpTool("list_webhook_messages", "List webhook messages", ListTool);

        webhooks.MapGet("/{webhook_id}/messages/{message_id}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.WebhooksRead)
            .WithName("webhook_message.get")
            .WithSummary("Get one webhook message with the exact body sent and every try's request, response and latency.")
            .WithErrors([.. ProjectCodes, WebhooksErrors.NotFound, WebhooksErrors.MessageNotFound, AccessErrors.AgentApprovalRequired]);

        webhooks.MapPost("/{webhook_id}/messages/{message_id}/replay", ReplayAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.WebhooksWrite)
            .WithName("webhook_message.replay")
            .WithSummary("Send a final message once more, now, with the same webhook-id and body, to the webhook's current URL.")
            .WithErrors([.. ProjectCodes, WebhooksErrors.NotFound, WebhooksErrors.MessageNotFound, WebhooksErrors.MessageNotFinal, WebhooksErrors.Disabled,
                WebhooksErrors.AttemptLimit, WebhooksErrors.Backlog, AccessErrors.CsrfFailed])
            .McpTool("replay_webhook_message", "Replay a webhook message", ReplayTool);

        webhooks.MapPost("/{webhook_id}/recover", RecoverAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.WebhooksWrite)
            .WithName("webhook.recover")
            .WithSummary("Send again, oldest first, up to 1,000 of a webhook's failed and canceled messages made in a time range.")
            .WithErrors([.. ProjectCodes, WebhooksErrors.NotFound, WebhooksErrors.Disabled, AccessErrors.CsrfFailed]);

        webhooks.MapPost("/{webhook_id}/send_test", SendTestAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.WebhooksWrite)
            .WithName("webhook.send_test")
            .WithSummary("Send a webhook a signed test event once, also while it is off. A webhook takes 10 test events an hour.")
            .WithErrors([.. ProjectCodes, WebhooksErrors.NotFound, WebhooksErrors.Backlog, WebhooksErrors.TestLimitReached, AccessErrors.CsrfFailed])
            .McpTool("send_test_webhook", "Send a test webhook", TestTool);
    }

    private static async Task<Results<Ok<Page<WebhookMessageBody>>, ProblemResult>> ListAsync(
        [FromRoute(Name = "webhook_id")] WebhookId webhookId,
        [FromQuery(Name = "status")] string? status,
        PageRequest page,
        ITenantContext tenant,
        NpgsqlDataSource database,
        CancellationToken cancellationToken)
    {
        if (status is not null && !MessageStates.All.Contains(status))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("query", "status", "invalid",
                "status is pending, retrying, succeeded, failed or canceled."));
        }

        (DateTimeOffset, Guid)? before = null;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(keys[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                || keys[1].ValueKind != JsonValueKind.String
                || !WebhookMessageId.TryParse(keys[1].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            before = (at, id.Value);
        }

        var projectId = ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (await WebhookStore.FindAsync(connection, transaction, projectId, webhookId, forUpdate: false, cancellationToken).ConfigureAwait(false) is null)
        {
            return NotFound(webhookId);
        }

        var rows = await MessageStore.ListAsync(connection, transaction, projectId, webhookId, status, before, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(WebhookMessageBody.From)], m => [m.CreatedAt, m.Id.ToString()]));
    }

    private static async Task<Results<Ok<WebhookMessageDetailBody>, ProblemResult>> GetAsync(
        [FromRoute(Name = "webhook_id")] WebhookId webhookId,
        [FromRoute(Name = "message_id")] WebhookMessageId messageId,
        ITenantContext tenant,
        HttpContext http,
        NpgsqlDataSource database,
        CancellationToken cancellationToken)
    {
        // Spec 0058, AC-16: a body carries rows past every table rule, so an agent reads it only with admin.
        if (tenant.Actor.Type == ActorType.Agent && http.CallerScopesOf()?.Contains(PermissionScopes.Admin) != true)
        {
            return AccessErrors.AgentApprovalRequired.Problem(
                "A webhook message's body carries the project's rows past every table rule, and this agent token does not hold the admin scope. List the messages instead, or have a person read it.");
        }

        var projectId = ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        // One snapshot, so a try that ends between the two reads shows in both the message and its tries or in neither.
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken).ConfigureAwait(false);
        await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (await WebhookStore.FindAsync(connection, transaction, projectId, webhookId, forUpdate: false, cancellationToken).ConfigureAwait(false) is null)
        {
            return NotFound(webhookId);
        }

        if (await MessageStore.FindAsync(connection, transaction, projectId, webhookId, messageId, forUpdate: false, cancellationToken).ConfigureAwait(false) is not { } found)
        {
            return MessageNotFound(messageId);
        }

        var attempts = await AttemptStore.ListAsync(connection, transaction, projectId, messageId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(WebhookMessageDetailBody.From(found.Message, found.Body, attempts));
    }

    private static async Task<Results<Ok<WebhookMessageBody>, ProblemResult>> ReplayAsync(
        [FromRoute(Name = "webhook_id")] WebhookId webhookId,
        [FromRoute(Name = "message_id")] WebhookMessageId messageId,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IJobQueue queue,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IOptions<WebhooksOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (await WebhookStore.FindAsync(connection, transaction, projectId, webhookId, forUpdate: true, cancellationToken).ConfigureAwait(false) is not { } endpoint)
        {
            return NotFound(webhookId);
        }

        if (await MessageStore.FindAsync(connection, transaction, projectId, webhookId, messageId, forUpdate: true, cancellationToken).ConfigureAwait(false) is not { } found)
        {
            return MessageNotFound(messageId);
        }

        var message = found.Message;
        if (message.IsOpen)
        {
            return WebhooksErrors.MessageNotFinal.Problem($"The message {messageId} is {message.Status}; replay it once it succeeds or fails.");
        }

        if (!endpoint.Webhook.Enabled)
        {
            return Off(webhookId);
        }

        if (message.AttemptCount >= MessageStates.MaxAttempts)
        {
            return WebhooksErrors.AttemptLimit.Problem($"The message {messageId} has had {message.AttemptCount} tries, the most a message keeps.");
        }

        var max = options.Value.MaxPendingPerEndpoint;
        if (await MessageStore.CountOpenAsync(connection, transaction, projectId, webhookId, cancellationToken).ConfigureAwait(false) >= max)
        {
            return Backlog(webhookId, max);
        }

        await MessageStore.ReopenAsync(connection, transaction, projectId, messageId, now, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, WebhookMessageReplayed.Definition, tenant.OrganizationId, projectId, null,
            new WebhookMessageReplayed(webhookId, messageId), now, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<(string Name, object? Value)> before = [("message_id", messageId.ToString()), ("status", message.Status)];
        IReadOnlyList<(string Name, object? Value)> after = [("message_id", messageId.ToString()), ("status", MessageStates.Pending)];
        await audit.WriteAsync(connection, transaction, new AuditEntry(WebhookMessageReplayed.Type, "webhook", webhookId.ToString(),
            AuditDiff.Of(before, after), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await WebhookJobs.WakeAsync(queue, connection, transaction, webhookId, projectId, tenant.OrganizationId, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(WebhookMessageBody.From(message with { Status = MessageStates.Pending, NextAttemptAt = now, CompletedAt = null }));
    }

    private static async Task<Results<Ok<WebhookRecoverBody>, ProblemResult>> RecoverAsync(
        [FromRoute(Name = "webhook_id")] WebhookId webhookId,
        RecoverWebhookRequest request,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IJobQueue queue,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IOptions<WebhooksOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = time.GetUtcNow();
        var since = request.Since!.Value;
        var until = request.Until ?? now;
        if (since >= until)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "since", "out_of_range", "since must be before until (which is now when left out)."));
        }

        var projectId = ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (await WebhookStore.FindAsync(connection, transaction, projectId, webhookId, forUpdate: true, cancellationToken).ConfigureAwait(false) is not { } endpoint)
        {
            return NotFound(webhookId);
        }

        if (!endpoint.Webhook.Enabled)
        {
            return Off(webhookId);
        }

        var room = Math.Max(0, options.Value.MaxPendingPerEndpoint
            - await MessageStore.CountOpenAsync(connection, transaction, projectId, webhookId, cancellationToken).ConfigureAwait(false));
        var matching = await MessageStore.CountRecoverableAsync(connection, transaction, projectId, webhookId, since, until, cancellationToken).ConfigureAwait(false);
        var replayed = await MessageStore.RecoverAsync(connection, transaction, projectId, webhookId, since, until, Math.Min(MaxRecover, room), now, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, WebhookRecovered.Definition, tenant.OrganizationId, projectId, null,
            new WebhookRecovered(webhookId, since, until, replayed), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(WebhookRecovered.Type, "webhook", webhookId.ToString(),
            AuditDiff.Of(null, [("since", since), ("until", until), ("replayed", replayed)]), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        if (replayed > 0)
        {
            await WebhookJobs.WakeAsync(queue, connection, transaction, webhookId, projectId, tenant.OrganizationId, cancellationToken).ConfigureAwait(false);
        }

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new WebhookRecoverBody(replayed, matching - replayed));
    }

    private static async Task<Results<Ok<WebhookMessageBody>, ProblemResult>> SendTestAsync(
        [FromRoute(Name = "webhook_id")] WebhookId webhookId,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IJobQueue queue,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IOptions<WebhooksOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (await WebhookStore.FindAsync(connection, transaction, projectId, webhookId, forUpdate: true, cancellationToken).ConfigureAwait(false) is null)
        {
            return NotFound(webhookId);
        }

        var (count, oldest) = await MessageStore.CountTestsAsync(connection, transaction, projectId, webhookId, now - TimeSpan.FromHours(1), cancellationToken).ConfigureAwait(false);
        if (count >= TestMessages.PerHour)
        {
            var wait = oldest is { } first ? (long)Math.Ceiling((first + TimeSpan.FromHours(1) - now).TotalSeconds) : 1;
            return WebhooksErrors.TestLimitReached.Problem($"The webhook {webhookId} already took {TestMessages.PerHour} test events in the last hour.")
                .WithHeader("Retry-After", Math.Max(1, wait).ToString(CultureInfo.InvariantCulture));
        }

        var max = options.Value.MaxPendingPerEndpoint;
        if (await MessageStore.CountOpenAsync(connection, transaction, projectId, webhookId, cancellationToken).ConfigureAwait(false) >= max)
        {
            return Backlog(webhookId, max);
        }

        var messageId = WebhookMessageId.New();
        var eventId = EventId.New();
        await MessageStore.InsertAsync(connection, transaction, projectId, messageId, webhookId, eventId, TestMessages.Type,
            TestMessages.Body(eventId, webhookId, now), now, null, test: true, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, WebhookTestSent.Definition, tenant.OrganizationId, projectId, null,
            new WebhookTestSent(webhookId, messageId), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(WebhookTestSent.Type, "webhook", webhookId.ToString(),
            AuditDiff.Of(null, [("message_id", messageId.ToString())]), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await WebhookJobs.WakeAsync(queue, connection, transaction, webhookId, projectId, tenant.OrganizationId, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(new WebhookMessageBody(messageId, webhookId, eventId, TestMessages.Type, true, MessageStates.Pending, 0, now, null, null, null, now, null));
    }

    private static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("A webhook message endpoint ran with no project in the tenant context.");

    private static ProblemResult NotFound(WebhookId id) => WebhooksErrors.NotFound.Problem($"The project has no webhook {id}.");

    private static ProblemResult MessageNotFound(WebhookMessageId id) => WebhooksErrors.MessageNotFound.Problem($"The webhook has no message {id}.");

    private static ProblemResult Off(WebhookId id) =>
        WebhooksErrors.Disabled.Problem($"The webhook {id} is off, so it would send nothing. Turn it on first.");

    private static ProblemResult Backlog(WebhookId id, int max) =>
        WebhooksErrors.Backlog.Problem($"The webhook {id} already holds {max} open messages (Webhooks:MaxPendingPerEndpoint).");
}
