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
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Permissions;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Webhooks.Delivery;
using Orvano.Modules.Webhooks.Persistence;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Webhooks.Endpoints;

/// <summary>
/// The webhook endpoints (spec 0057, "API surface"): <c>/v1/webhooks</c>, <c>management</c>, in the project the
/// <c>Orvano-Project</c> header names. Every read and write is plain Npgsql behind the project wall; every change writes
/// its event and audit row in its transaction and commits through <see cref="ChangeCommitter"/>.
/// </summary>
internal static class WebhookEndpoints
{
    private const string ListTool = """
        List the project's webhook endpoints, newest first, one page at a time (limit 1 to 200, default 50; pass next_cursor as cursor). Each has its URL, event patterns, whether it is on, and its newest delivery. Secrets are never listed.
        """;

    private const string CreateTool = """
        Create a webhook: Orvano POSTs each of the project's events matching its patterns to the url, signed in the Standard Webhooks format. Inputs: url (https, a public address; at most 2,048 characters), events (1 to 20 patterns such as db.default.todos.* or storage.avatars.created, or * for every event; list_webhooks shows existing ones), description (optional, at most 200 characters) and enabled (default true). Needs the admin scope, since it sends the project's rows to an address outside Orvano; without it the answer is agent.approval_required and a person must create it. The answer's secret is always null for an agent: the signing secret is made and used, and a person reads a new one by rotating it in the console. Check deliveries with list_webhook_messages and send_test_webhook. Try it first with dry_run: true.
        """;

    private static readonly ErrorDefinition[] ProjectCodes = [ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound];

    public static void Map(RouteGroupBuilder webhooks)
    {
        webhooks.MapGet("", ListAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.WebhooksRead)
            .WithName("webhook.list")
            .WithSummary("List the project's webhooks, newest first, each with its newest delivery.")
            .WithErrors(ProjectCodes)
            .McpTool("list_webhooks", "List webhooks", ListTool);

        webhooks.MapPost("", CreateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.WebhooksWrite)
            .WithSecretResponse()
            .WithholdsSecretFromAgents()
            .WithName("webhook.create")
            .WithSummary("Create a webhook: an HTTPS URL that receives the project's events matching its patterns, signed. The answer holds the signing secret, shown this once (null to an agent).")
            .WithErrors([.. ProjectCodes, WebhooksErrors.LimitReached, WebhooksErrors.UrlInvalid, WebhooksErrors.UrlNotAllowed, WebhooksErrors.EventPatternInvalid,
                AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed])
            .McpTool("create_webhook", "Create a webhook", CreateTool);

        webhooks.MapGet("/event_types", EventTypesAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.WebhooksRead)
            .WithName("webhook_event_type.list")
            .WithSummary("List the event types a webhook can receive, with their topic form.")
            .WithErrors(ProjectCodes);

        webhooks.MapGet("/{webhook_id}", GetAsync)
            .RequiresRole(ApiRole.Viewer)
            .AllowsAgents(ApiScopes.WebhooksRead)
            .WithName("webhook.get")
            .WithSummary("Get one of the project's webhooks with its newest delivery.")
            .WithErrors([.. ProjectCodes, WebhooksErrors.NotFound]);

        webhooks.MapPatch("/{webhook_id}", UpdateAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.WebhooksWrite)
            .WithName("webhook.update")
            .WithSummary("Change a webhook's URL, event patterns, description, or turn it on or off.")
            .WithErrors([.. ProjectCodes, WebhooksErrors.NotFound, WebhooksErrors.UrlInvalid, WebhooksErrors.UrlNotAllowed, WebhooksErrors.EventPatternInvalid,
                AccessErrors.AgentApprovalRequired, AccessErrors.CsrfFailed]);

        webhooks.MapDelete("/{webhook_id}", DeleteAsync)
            .RequiresRole(ApiRole.Developer)
            .AllowsAgents(ApiScopes.WebhooksWrite)
            .WithName("webhook.delete")
            .WithSummary("Delete a webhook and its messages. Pending messages are never sent.")
            .WithErrors([.. ProjectCodes, WebhooksErrors.NotFound, AccessErrors.CsrfFailed]);

        // Spec 0067, AC-8: no agent mark, so no agent ever reads a signing secret.
        webhooks.MapPost("/{webhook_id}/rotate_secret", RotateAsync)
            .RequiresRole(ApiRole.Developer)
            .WithSecretResponse()
            .WithName("webhook.rotate_secret")
            .WithSummary("Give a webhook a new signing secret. The old one keeps signing beside it for the grace period. The answer holds the new secret, shown this once.")
            .WithErrors([.. ProjectCodes, WebhooksErrors.NotFound, AccessErrors.CsrfFailed]);
    }

    private static async Task<Ok<Page<WebhookBody>>> ListAsync(
        PageRequest page, ITenantContext tenant, NpgsqlDataSource database, TimeProvider time, CancellationToken cancellationToken)
    {
        (DateTimeOffset, Guid)? before = null;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(keys[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                || keys[1].ValueKind != JsonValueKind.String
                || !WebhookId.TryParse(keys[1].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            before = (at, id.Value);
        }

        var projectId = ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var rows = await WebhookStore.ListAsync(connection, transaction, projectId, before, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        return TypedResults.Ok(page.ToPage([.. rows.Select(r => WebhookBody.From(r.Webhook, r.Last, now))], w => [w.CreatedAt, w.Id.ToString()]));
    }

    private static Ok<WebhookEventTypeList> EventTypesAsync() =>
        TypedResults.Ok(new WebhookEventTypeList([.. DeliverableEvents.All.Select(d => new WebhookEventTypeBody(d.Type, d.Summary, d.Resource, ExampleTopic(d.Type, d.Resource)))]));

    private static async Task<Results<Created<WebhookWithSecretBody>, ProblemResult>> CreateAsync(
        CreateWebhookRequest request,
        ITenantContext tenant,
        HttpContext http,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        ISecretProtector secrets,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        WebhookGuard guard,
        IOptions<WebhooksOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (AgentRefusal(tenant, http, "Creating a webhook sends the project's rows to an address outside Orvano") is { } refusal)
        {
            return refusal;
        }

        var (url, urlError, urlDetail) = WebhookUrl.Check(request.Url, guard);
        if (urlError is not null)
        {
            return urlError.Problem(urlDetail!);
        }

        if (EventPatternSet.Parse(request.Events, WebhookPatterns.Max, "webhook", out var patternProblem) is not { } patterns)
        {
            return WebhooksErrors.EventPatternInvalid.Problem(patternProblem!);
        }

        var errors = new List<FieldError>();
        var description = Description(request.Description, errors);
        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        var id = WebhookId.New();
        var secret = WebhookSecret.New();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {projectId} no longer exists.");
        }

        await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await WebhooksSql.LockEndpointsAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var limit = options.Value.MaxPerProject;
        if (await WebhookStore.CountAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false) >= limit)
        {
            return WebhooksErrors.LimitReached.Problem($"The project already holds {limit} webhooks, the most allowed.");
        }

        var sealedSecret = await secrets.ProtectAsync(SecretScope.ForProject(projectId), WebhookSecret.Purpose, secret, id.ToString(), cancellationToken).ConfigureAwait(false);
        var webhook = new StoredWebhook(id, projectId, url!, patterns.Texts, description, request.Enabled ?? true, sealedSecret, null, null, null, now, now);
        await WebhookStore.InsertAsync(connection, transaction, webhook, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, WebhookCreated.Definition, tenant.OrganizationId, projectId, null,
            new WebhookCreated(id, WebhookUrl.Redacted(webhook.Url), webhook.Events, webhook.Enabled), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(WebhookCreated.Type, "webhook", id.ToString(),
            AuditDiff.Of(null, webhook.AuditFields()), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        // Spec 0067, AC-8: an agent never reads the signing secret, over HTTP or MCP alike.
        var shown = dryRun.Active || tenant.Actor.Type == ActorType.Agent ? null : secret.Reveal();
        return ApiResults.Created($"/v1/webhooks/{id}", WebhookWithSecretBody.From(webhook, null, now, shown));
    }

    private static async Task<Results<Ok<WebhookBody>, ProblemResult>> GetAsync(
        [FromRoute(Name = "webhook_id")] WebhookId webhookId, ITenantContext tenant, NpgsqlDataSource database, TimeProvider time, CancellationToken cancellationToken)
    {
        var projectId = ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var found = await WebhookStore.FindAsync(connection, transaction, projectId, webhookId, forUpdate: false, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return found is { } row ? TypedResults.Ok(WebhookBody.From(row.Webhook, row.Last, time.GetUtcNow())) : NotFound(webhookId);
    }

    private static async Task<Results<Ok<WebhookBody>, ProblemResult>> UpdateAsync(
        [FromRoute(Name = "webhook_id")] WebhookId webhookId,
        UpdateWebhookRequest request,
        ITenantContext tenant,
        HttpContext http,
        NpgsqlDataSource database,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        WebhookGuard guard,
        IDryRunContext dryRun,
        WebhooksMetrics metrics,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if ((request.Url.HasValue || request.Events.HasValue)
            && AgentRefusal(tenant, http, "Changing a webhook's URL or event patterns changes which rows leave Orvano and where they go") is { } refusal)
        {
            return refusal;
        }

        var errors = new List<FieldError>();
        string? url = null;
        if (request.Url.HasValue)
        {
            if (request.Url.Value is null)
            {
                errors.Add(new FieldError("body", "url", "required", "A webhook always has a URL; leave the field out to keep it."));
            }
            else
            {
                var (checkedUrl, urlError, urlDetail) = WebhookUrl.Check(request.Url.Value, guard);
                if (urlError is not null)
                {
                    return urlError.Problem(urlDetail!);
                }

                url = checkedUrl;
            }
        }

        IReadOnlyList<string>? events = null;
        if (request.Events.HasValue)
        {
            if (request.Events.Value is null)
            {
                errors.Add(new FieldError("body", "events", "required", "A webhook always has 1 to 50 event patterns; leave the field out to keep them."));
            }
            else if (EventPatternSet.Parse(request.Events.Value, WebhookPatterns.Max, "webhook", out var patternProblem) is not { } patterns)
            {
                return WebhooksErrors.EventPatternInvalid.Problem(patternProblem!);
            }
            else
            {
                events = patterns.Texts;
            }
        }

        string? description = null;
        if (request.Description.HasValue)
        {
            description = Description(request.Description.Value, errors);
        }

        bool? enabled = null;
        if (request.Enabled.HasValue)
        {
            if (request.Enabled.Value is null)
            {
                errors.Add(new FieldError("body", "enabled", "required", "enabled is true or false; leave the field out to keep it."));
            }
            else
            {
                enabled = request.Enabled.Value;
            }
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (await WebhookStore.FindAsync(connection, transaction, projectId, webhookId, forUpdate: true, cancellationToken).ConfigureAwait(false) is not { } found)
        {
            return NotFound(webhookId);
        }

        var before = found.Webhook;
        var after = before with
        {
            Url = url ?? before.Url,
            Events = events ?? before.Events,
            Description = request.Description.HasValue ? description : before.Description,
            Enabled = enabled ?? before.Enabled,
        };
        var changed = new List<string>();
        if (after.Url != before.Url)
        {
            changed.Add("url");
        }

        if (!after.Events.SequenceEqual(before.Events, StringComparer.Ordinal))
        {
            changed.Add("events");
        }

        if (after.Description != before.Description)
        {
            changed.Add("description");
        }

        if (after.Enabled != before.Enabled)
        {
            changed.Add("enabled");
        }

        if (changed.Count == 0)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(WebhookBody.From(before, found.Last, now));
        }

        after = after with { UpdatedAt = now };
        if ((after.Enabled && !before.Enabled) || after.Url != before.Url)
        {
            // Spec 0058, AC-15: turning it on or pointing it elsewhere starts its health afresh.
            after = after with { DisabledReason = null, DisabledAt = null, DisabledNotifiedAt = null, FailingSince = null, HealthResetAt = now };
        }

        await WebhookStore.UpdateAsync(connection, transaction, after, cancellationToken).ConfigureAwait(false);
        var canceled = 0;
        if (before.Enabled && !after.Enabled)
        {
            // AC-15: turned off by a member, its open messages that are not tests and have no try in flight end canceled.
            canceled = await MessageStore.CancelOpenAsync(connection, transaction, projectId, webhookId, now, cancellationToken).ConfigureAwait(false);
        }

        var oldFields = before.AuditFields().Where(f => changed.Contains(f.Name)).ToList();
        var newFields = after.AuditFields().Where(f => changed.Contains(f.Name)).ToList();
        await outbox.WriteAsync(connection, transaction, WebhookUpdated.Definition, tenant.OrganizationId, projectId, null,
            new WebhookUpdated(webhookId, changed), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(WebhookUpdated.Type, "webhook", webhookId.ToString(),
            AuditDiff.Of(oldFields, newFields), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        for (var i = 0; i < canceled && !dryRun.Active; i++)
        {
            metrics.Finished(DeliveryOutcome.Canceled);
        }

        return TypedResults.Ok(WebhookBody.From(after, found.Last, now));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "webhook_id")] WebhookId webhookId,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (await WebhookStore.FindAsync(connection, transaction, projectId, webhookId, forUpdate: true, cancellationToken).ConfigureAwait(false) is not { } found)
        {
            return NotFound(webhookId);
        }

        await WebhookStore.DeleteAsync(connection, transaction, projectId, webhookId, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, WebhookDeleted.Definition, tenant.OrganizationId, projectId, null,
            new WebhookDeleted(webhookId), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(WebhookDeleted.Type, "webhook", webhookId.ToString(),
            AuditDiff.Of(found.Webhook.AuditFields(), null), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return ApiResults.NoContent();
    }

    private static async Task<Results<Ok<WebhookWithSecretBody>, ProblemResult>> RotateAsync(
        [FromRoute(Name = "webhook_id")] WebhookId webhookId,
        RotateWebhookSecretRequest request,
        ITenantContext tenant,
        NpgsqlDataSource database,
        ISecretProtector secrets,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        IOptions<WebhooksOptions> options,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var max = options.Value.MaxRotationGrace;
        var grace = request.GraceSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : options.Value.RotationGrace;
        if (grace > max)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "grace_seconds", "out_of_range",
                $"grace_seconds is at most {(long)max.TotalSeconds} on this instance (Webhooks:MaxRotationGrace)."));
        }

        var projectId = ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (await WebhookStore.FindAsync(connection, transaction, projectId, webhookId, forUpdate: true, cancellationToken).ConfigureAwait(false) is not { } found)
        {
            return NotFound(webhookId);
        }

        var secret = WebhookSecret.New();
        var sealedSecret = await secrets.ProtectAsync(SecretScope.ForProject(projectId), WebhookSecret.Purpose, secret, webhookId.ToString(), cancellationToken).ConfigureAwait(false);
        var keepOld = grace > TimeSpan.Zero;
        var rotated = found.Webhook with
        {
            Secret = sealedSecret,
            PreviousSecret = keepOld ? found.Webhook.Secret : null,
            PreviousSecretExpiresAt = keepOld ? now + grace : null,
            SecretRotatedAt = now,
            UpdatedAt = now,
        };
        await WebhookStore.UpdateAsync(connection, transaction, rotated, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, WebhookSecretRotated.Definition, tenant.OrganizationId, projectId, null,
            new WebhookSecretRotated(webhookId, rotated.PreviousSecretExpiresAt), now, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<(string Name, object? Value)> before = [("secret_rotated_at", found.Webhook.SecretRotatedAt), ("previous_secret_expires_at", found.Webhook.LivePreviousUntil(now))];
        IReadOnlyList<(string Name, object? Value)> after = [("secret_rotated_at", rotated.SecretRotatedAt), ("previous_secret_expires_at", rotated.PreviousSecretExpiresAt)];
        await audit.WriteAsync(connection, transaction, new AuditEntry(WebhookSecretRotated.Type, "webhook", webhookId.ToString(),
            AuditDiff.Of(before, after), tenant.OrganizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(WebhookWithSecretBody.From(rotated, found.Last, now, dryRun.Active ? null : secret.Reveal()));
    }

    // Spec 0057, AC-18: an agent picks where data goes, which data, or the signing secret only with admin.
    private static ProblemResult? AgentRefusal(ITenantContext tenant, HttpContext http, string why) =>
        tenant.Actor.Type == ActorType.Agent && http.CallerScopesOf()?.Contains(PermissionScopes.Admin) != true
            ? AccessErrors.AgentApprovalRequired.Problem($"{why}, and this agent token does not hold the admin scope. A person must make this change.")
            : null;

    private static string? Description(string? text, List<FieldError> errors)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        if (trimmed.Length > 200 || trimmed.Any(char.IsControl))
        {
            errors.Add(new FieldError("body", "description", "invalid_format", "A description is at most 200 characters with no control characters."));
            return null;
        }

        return trimmed;
    }

    // The type with each <noun> in the middle, such as db.<database>.<table>.created, or the type when it takes no resource.
    private static string ExampleTopic(string type, string? resource)
    {
        if (resource is null)
        {
            return type;
        }

        var parts = type.Split('.');
        return $"{parts[0]}.{string.Join('.', resource.Split('.').Select(noun => $"<{noun}>"))}.{parts[2]}";
    }

    private static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("A webhook endpoint ran with no project in the tenant context.");

    private static ProblemResult NotFound(WebhookId id) => WebhooksErrors.NotFound.Problem($"The project has no webhook {id}.");
}

/// <summary>The most event patterns one webhook holds (spec 0057, AC-8).</summary>
internal static class WebhookPatterns
{
    public const int Max = 50;
}
