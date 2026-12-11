using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Email.Persistence;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Email.Topics;

/// <summary>An email topic users subscribe to.</summary>
/// <param name="Id">The topic's ID.</param>
/// <param name="Key">Its key, such as <c>news</c>: how every call names it. It never changes.</param>
/// <param name="Name">Its name, shown to users.</param>
/// <param name="Description">What users get from it, or <see langword="null"/>.</param>
/// <param name="SelfService">Whether users may see and join it themselves. A topic that is not is hidden from users who are not on it, but anyone on it can leave.</param>
/// <param name="SubscriberCount">How many users are subscribed now.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="UpdatedAt">When it last changed.</param>
internal sealed record EmailTopic(EmailTopicId Id, string Key, string Name, string? Description, bool SelfService, int SubscriberCount, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static EmailTopic From(Topic topic, int subscribers) =>
        new(topic.Id, topic.Key, topic.Name, topic.Description, topic.SelfService, subscribers, topic.CreatedAt, topic.UpdatedAt);
}

/// <summary>A new topic.</summary>
internal sealed class CreateTopicRequest
{
    /// <summary>The key: 1 to 63 of a to z, 0 to 9, _ and -, starting with a letter or digit, such as <c>news</c>. It never changes.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Key { get; init; }

    /// <summary>The name users see, 1 to 100 characters.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Name { get; init; }

    /// <summary>What users get from it, at most 500 characters.</summary>
    public string? Description { get; init; }

    /// <summary>Whether users may see and join it themselves. Default <see langword="true"/>.</summary>
    public bool? SelfService { get; init; }
}

/// <summary>A change to a topic. Send only the fields to change; the key never changes.</summary>
internal sealed class UpdateTopicRequest
{
    /// <summary>The name users see, 1 to 100 characters.</summary>
    public Optional<string?> Name { get; init; }

    /// <summary>What users get from it, at most 500 characters; <see langword="null"/> clears it.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Whether users may see and join it themselves.</summary>
    public Optional<bool?> SelfService { get; init; }
}

/// <summary>One user's row on a topic.</summary>
/// <param name="UserId">The user.</param>
/// <param name="Email">The user's current address. Only the console's list answers it; a key's list answers <see langword="null"/>.</param>
/// <param name="State"><c>subscribed</c>, or <c>opted_out</c> when the user said no. Only the user can undo an opt out.</param>
/// <param name="ChangedBy">Who made the last change: <c>user</c>, <c>link</c> (the unsubscribe link), <c>server</c> (a key) or <c>console</c>.</param>
/// <param name="CreatedAt">When the row was made.</param>
/// <param name="UpdatedAt">When the state last changed.</param>
internal sealed record TopicSubscriber(UserId UserId, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Email,
    string State, string ChangedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static TopicSubscriber From(Subscription row, string? email) => new(row.UserId, email, row.State, row.ChangedBy, row.CreatedAt, row.UpdatedAt);
}

/// <summary>A user to subscribe to a topic.</summary>
internal sealed class AddSubscriberRequest
{
    /// <summary>The user's ID (<c>usr_</c>), one of the project's users.</summary>
    [Required]
    public required UserId UserId { get; init; }
}

/// <summary>Names the logger of the topic endpoints.</summary>
internal sealed class TopicEndpointsLog;

/// <summary>
/// The topic and subscriber operations of spec 0054 (AC-1, AC-2, AC-7 to AC-9), mapped twice over the same handlers: on
/// <c>/v1/topics</c> as <c>server</c> operations (<c>topic.*</c>, a key's <c>email.read</c> or <c>email.write</c>), and on
/// <c>/v1/email/topics</c> as <c>management</c> operations (<c>email_topic.*</c>, viewer reads and developer changes).
/// </summary>
internal static partial class TopicEndpoints
{
    private static readonly ErrorDefinition[] ProjectCodes = [ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound];

    public static void MapServer(RouteGroupBuilder topics)
    {
        topics.MapGet("", ListAsync).RequiresScope(ApiScopes.EmailRead)
            .WithName("topic.list").WithSummary("List the project's email topics, by key.").WithErrors(ProjectCodes);
        topics.MapPost("", CreateAsync).RequiresScope(ApiScopes.EmailWrite)
            .WithName("topic.create").WithSummary("Create an email topic users can subscribe to, such as news.")
            .WithErrors([.. ProjectCodes, EmailErrors.TopicExists, EmailErrors.TopicLimitReached]);
        topics.MapGet("/{topic}", GetAsync).RequiresScope(ApiScopes.EmailRead)
            .WithName("topic.get").WithSummary("Get one email topic by its key.").WithErrors([.. ProjectCodes, EmailErrors.TopicNotFound]);
        topics.MapPatch("/{topic}", UpdateAsync).RequiresScope(ApiScopes.EmailWrite)
            .WithName("topic.update").WithSummary("Change a topic's name, description or self service flag. Its key never changes.")
            .WithErrors([.. ProjectCodes, EmailErrors.TopicNotFound]);
        topics.MapDelete("/{topic}", DeleteAsync).RequiresScope(ApiScopes.EmailWrite)
            .WithName("topic.delete").WithSummary("Delete a topic with every subscription it had. Its queued emails are skipped. An agent may only dry run it.")
            .WithErrors([.. ProjectCodes, EmailErrors.TopicNotFound, AccessErrors.AgentApprovalRequired]);
        topics.MapGet("/{topic}/subscribers", ListSubscribersAsync).RequiresScope(ApiScopes.EmailRead)
            .WithName("topic.list_subscribers").WithSummary("List a topic's subscribers and opt outs, by user ID.")
            .WithErrors([.. ProjectCodes, EmailErrors.TopicNotFound]);
        topics.MapPost("/{topic}/subscribers", AddSubscriberAsync).RequiresScope(ApiScopes.EmailWrite)
            .WithName("topic.add_subscriber").WithSummary("Subscribe one of the project's users to a topic. A user who opted out can only come back themselves. An agent may only dry run it.")
            .WithErrors([.. ProjectCodes, EmailErrors.TopicNotFound, EmailErrors.SubscriberOptedOut, EmailErrors.RecipientNotFound, AccessErrors.AgentApprovalRequired]);
        topics.MapDelete("/{topic}/subscribers/{user_id}", RemoveSubscriberAsync).RequiresScope(ApiScopes.EmailWrite)
            .WithName("topic.remove_subscriber").WithSummary("Take a user off a topic. A user's own opt out is kept.")
            .WithErrors([.. ProjectCodes, EmailErrors.TopicNotFound]);
    }

    public static void MapManagement(RouteGroupBuilder topics)
    {
        topics.MapGet("", ListAsync).RequiresRole(ApiRole.Viewer)
            .WithName("email_topic.list").WithSummary("List the project's email topics, by key.").WithErrors(ProjectCodes);
        topics.MapPost("", CreateAsync).RequiresRole(ApiRole.Developer)
            .WithName("email_topic.create").WithSummary("Create an email topic users can subscribe to, such as news.")
            .WithErrors([.. ProjectCodes, EmailErrors.TopicExists, EmailErrors.TopicLimitReached, AccessErrors.CsrfFailed]);
        topics.MapGet("/{topic}", GetAsync).RequiresRole(ApiRole.Viewer)
            .WithName("email_topic.get").WithSummary("Get one email topic by its key.").WithErrors([.. ProjectCodes, EmailErrors.TopicNotFound]);
        topics.MapPatch("/{topic}", UpdateAsync).RequiresRole(ApiRole.Developer)
            .WithName("email_topic.update").WithSummary("Change a topic's name, description or self service flag. Its key never changes.")
            .WithErrors([.. ProjectCodes, EmailErrors.TopicNotFound, AccessErrors.CsrfFailed]);
        topics.MapDelete("/{topic}", DeleteAsync).RequiresRole(ApiRole.Developer)
            .WithName("email_topic.delete").WithSummary("Delete a topic with every subscription it had. Its queued emails are skipped.")
            .WithErrors([.. ProjectCodes, EmailErrors.TopicNotFound, AccessErrors.CsrfFailed]);
        topics.MapGet("/{topic}/subscribers", ListSubscribersAsync).RequiresRole(ApiRole.Viewer)
            .WithName("email_topic.list_subscribers").WithSummary("List a topic's subscribers and opt outs, by user ID, with each user's email.")
            .WithErrors([.. ProjectCodes, EmailErrors.TopicNotFound]);
        topics.MapDelete("/{topic}/subscribers/{user_id}", RemoveSubscriberAsync).RequiresRole(ApiRole.Developer)
            .WithName("email_topic.remove_subscriber").WithSummary("Take a user off a topic. A user's own opt out is kept.")
            .WithErrors([.. ProjectCodes, EmailErrors.TopicNotFound, AccessErrors.CsrfFailed]);
    }

    private static async Task<Ok<Page<EmailTopic>>> ListAsync(PageRequest page, ITenantContext tenant, NpgsqlDataSource database, CancellationToken cancellationToken)
    {
        var after = page.AfterKeys(1) is { } keys ? StringKey(keys[0]) : null;
        var project = ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var topics = await TopicStore.ListAsync(connection, transaction, project, after, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        var counts = await TopicStore.SubscriberCountsAsync(connection, transaction, [.. topics.Select(t => t.Id.Value)], cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. topics.Select(t => EmailTopic.From(t, counts.GetValueOrDefault(t.Id.Value)))], t => [t.Key]));
    }

    private static async Task<Results<Ok<EmailTopic>, ProblemResult>> GetAsync([FromRoute(Name = "topic")] string key, ITenantContext tenant, NpgsqlDataSource database,
        CancellationToken cancellationToken)
    {
        var project = ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var topic = await TopicStore.FindAsync(connection, transaction, project, key, "", cancellationToken).ConfigureAwait(false);
        if (topic is null)
        {
            return NotFound(key);
        }

        var count = await SubscriptionStore.CountSubscribedAsync(connection, transaction, topic.Id, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(EmailTopic.From(topic, count));
    }

    private static async Task<Results<Created<EmailTopic>, ProblemResult>> CreateAsync(
        CreateTopicRequest request,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        IOptions<EmailOptions> options,
        TimeProvider time,
        ILogger<TopicEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var errors = new List<FieldError>();
        TopicRules.CheckKey(request.Key, errors);
        var name = TopicRules.CheckName(request.Name, errors);
        TopicRules.CheckDescription(request.Description, out var description, errors);
        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var project = ProjectOf(tenant);
        var now = time.GetUtcNow();
        var topic = new Topic(EmailTopicId.New(), request.Key, name!, description, request.SelfService ?? true, now, now);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {project} no longer exists.");
        }

        await EmailSql.LockAsync(connection, transaction, $"orvano.email.topics:{project}", cancellationToken).ConfigureAwait(false);
        var limit = options.Value.Topics.MaxPerProject;
        if (await TopicStore.CountAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false) >= limit)
        {
            return EmailErrors.TopicLimitReached.Problem($"The project already has {limit} topics, the most this instance allows (Email:Topics:MaxPerProject).");
        }

        if (!await TopicStore.InsertAsync(connection, transaction, project, topic, cancellationToken).ConfigureAwait(false))
        {
            return EmailErrors.TopicExists.Problem($"The project already has a topic with the key {topic.Key}.");
        }

        await outbox.WriteAsync(connection, transaction, EmailTopicChanged.Created, tenant.OrganizationId, project, null,
            new EmailTopicChanged(project, topic.Id, topic.Key, []), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(EmailTopicChanged.CreatedType, "email_topic", topic.Id.ToString(),
            AuditDiff.Of(null, topic.AuditFields()), tenant.OrganizationId, project, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            Log.Changed(logger, "created", topic.Id, project);
        }

        return ApiResults.Created($"{LocationBase(tenant)}/{topic.Key}", EmailTopic.From(topic, 0));
    }

    private static async Task<Results<Ok<EmailTopic>, ProblemResult>> UpdateAsync(
        [FromRoute(Name = "topic")] string key,
        UpdateTopicRequest request,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        ILogger<TopicEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var errors = new List<FieldError>();
        if (!request.Name.HasValue && !request.Description.HasValue && !request.SelfService.HasValue)
        {
            return PlatformErrors.ValidationFailed.Problem([new FieldError("body", "body", "required", "Send at least one field.")]);
        }

        string? name = null;
        if (request.Name.HasValue)
        {
            name = TopicRules.CheckName(request.Name.Value, errors);
        }

        string? description = null;
        if (request.Description.HasValue)
        {
            TopicRules.CheckDescription(request.Description.Value, out description, errors);
        }

        if (request.SelfService.HasValue && request.SelfService.Value is null)
        {
            errors.Add(new FieldError("body", "self_service", "required", "self_service is true or false; leave it out to keep it."));
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var project = ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var current = await TopicStore.FindAsync(connection, transaction, project, key, "FOR UPDATE", cancellationToken).ConfigureAwait(false);
        if (current is null)
        {
            return NotFound(key);
        }

        var next = current with
        {
            Name = request.Name.HasValue ? name! : current.Name,
            Description = request.Description.HasValue ? description : current.Description,
            SelfService = request.SelfService.HasValue ? request.SelfService.Value!.Value : current.SelfService,
        };
        var changed = new List<string>();
        if (next.Name != current.Name)
        {
            changed.Add("name");
        }

        if (next.Description != current.Description)
        {
            changed.Add("description");
        }

        if (next.SelfService != current.SelfService)
        {
            changed.Add("self_service");
        }

        var count = await SubscriptionStore.CountSubscribedAsync(connection, transaction, current.Id, cancellationToken).ConfigureAwait(false);
        if (changed.Count == 0)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(EmailTopic.From(current, count));
        }

        next = next with { UpdatedAt = now };
        await TopicStore.UpdateAsync(connection, transaction, next, cancellationToken).ConfigureAwait(false);
        var before = current.AuditFields().Where(f => changed.Contains(f.Name)).ToList();
        var after = next.AuditFields().Where(f => changed.Contains(f.Name)).ToList();
        await outbox.WriteAsync(connection, transaction, EmailTopicChanged.Updated, tenant.OrganizationId, project, null,
            new EmailTopicChanged(project, next.Id, next.Key, changed), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(EmailTopicChanged.UpdatedType, "email_topic", next.Id.ToString(),
            AuditDiff.Of(before, after), tenant.OrganizationId, project, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            Log.Changed(logger, "updated", next.Id, project);
        }

        return TypedResults.Ok(EmailTopic.From(next, count));
    }

    private static async Task<Results<NoContent, ProblemResult>> DeleteAsync(
        [FromRoute(Name = "topic")] string key,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        ILogger<TopicEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        if (tenant.Actor.Type == ActorType.Agent && !dryRun.Active)
        {
            return AgentRefused();
        }

        var project = ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var topic = await TopicStore.FindAsync(connection, transaction, project, key, "FOR UPDATE", cancellationToken).ConfigureAwait(false);
        if (topic is null)
        {
            return NotFound(key);
        }

        var count = await SubscriptionStore.CountSubscribedAsync(connection, transaction, topic.Id, cancellationToken).ConfigureAwait(false);
        await TopicStore.DeleteAsync(connection, transaction, topic.Id, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, EmailTopicChanged.Deleted, tenant.OrganizationId, project, null,
            new EmailTopicChanged(project, topic.Id, topic.Key, []), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(EmailTopicChanged.DeletedType, "email_topic", topic.Id.ToString(),
            AuditDiff.Of([.. topic.AuditFields(), ("subscriber_count", count)], null), tenant.OrganizationId, project, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            Log.Changed(logger, "deleted", topic.Id, project);
        }

        return ApiResults.NoContent();
    }

    private static async Task<Results<Ok<Page<TopicSubscriber>>, ProblemResult>> ListSubscribersAsync(
        [FromRoute(Name = "topic")] string key,
        [Description("Only rows in this state: subscribed or opted_out.")]
        [FromQuery(Name = "state")] string? state,
        PageRequest page,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IEndUserDirectory users,
        CancellationToken cancellationToken)
    {
        if (state is not null && !SubscriptionStates.IsState(state))
        {
            return PlatformErrors.ValidationFailed.Problem([new FieldError("query", "state", "invalid", "state is subscribed or opted_out.")]);
        }

        Guid? after = null;
        if (page.AfterKeys(1) is { } keys)
        {
            after = UserId.TryParse(StringKey(keys[0]), null, out var id) ? id.Value : throw PageRequest.InvalidCursor();
        }

        var project = ProjectOf(tenant);
        List<Subscription> rows;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
            var topic = await TopicStore.FindAsync(connection, transaction, project, key, "", cancellationToken).ConfigureAwait(false);
            if (topic is null)
            {
                return NotFound(key);
            }

            rows = await SubscriptionStore.ListAsync(connection, transaction, topic.Id, state, after, page.Limit + 1, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        // AC-9: only a console member sees addresses; a key reads its users through user.get if it needs them.
        Dictionary<UserId, string?> emails = [];
        if (tenant.Actor.Type == ActorType.Account && rows.Count > 0)
        {
            var found = await users.FindRecipientsAsync(project, [.. rows.Select(r => r.UserId)], cancellationToken).ConfigureAwait(false);
            emails = found.ToDictionary(f => f.UserId, f => f.Email);
        }

        return TypedResults.Ok(page.ToPage([.. rows.Select(r => TopicSubscriber.From(r, emails.GetValueOrDefault(r.UserId)))], s => [s.UserId]));
    }

    private static async Task<Results<Ok<TopicSubscriber>, ProblemResult>> AddSubscriberAsync(
        [FromRoute(Name = "topic")] string key,
        AddSubscriberRequest request,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IEndUserDirectory users,
        SubscriptionChanges changes,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (tenant.Actor.Type == ActorType.Agent && !dryRun.Active)
        {
            return AgentRefused();
        }

        var project = ProjectOf(tenant);
        var found = await users.FindRecipientsAsync(project, [request.UserId], cancellationToken).ConfigureAwait(false);
        if (found.Count == 0)
        {
            return EmailErrors.RecipientNotFound.Problem($"{request.UserId} is not a user of this project.");
        }

        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var topic = await TopicStore.FindAsync(connection, transaction, project, key, "FOR SHARE", cancellationToken).ConfigureAwait(false);
        if (topic is null)
        {
            return NotFound(key);
        }

        var result = await changes.ApplyAsync(connection, transaction, tenant.OrganizationId, project, topic, request.UserId, SubscriptionAction.Subscribe,
            ChangedBy.Server, now, cancellationToken).ConfigureAwait(false);
        if (result.Outcome == SubscriptionOutcome.RefusedOptedOut)
        {
            return EmailErrors.SubscriberOptedOut.Problem($"{request.UserId} opted out of {topic.Key}; only they can subscribe again.");
        }

        if (result.Outcome == SubscriptionOutcome.Unchanged)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        }

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(TopicSubscriber.From(result.Row!, null));
    }

    private static async Task<Results<NoContent, ProblemResult>> RemoveSubscriberAsync(
        [FromRoute(Name = "topic")] string key,
        [FromRoute(Name = "user_id")] UserId userId,
        ITenantContext tenant,
        NpgsqlDataSource database,
        SubscriptionChanges changes,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var project = ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var topic = await TopicStore.FindAsync(connection, transaction, project, key, "FOR SHARE", cancellationToken).ConfigureAwait(false);
        if (topic is null)
        {
            return NotFound(key);
        }

        var changedBy = tenant.Actor.Type == ActorType.Account ? ChangedBy.Console : ChangedBy.Server;
        var result = await changes.ApplyAsync(connection, transaction, tenant.OrganizationId, project, topic, userId, SubscriptionAction.Remove, changedBy, now,
            cancellationToken).ConfigureAwait(false);
        if (result.Outcome != SubscriptionOutcome.Changed)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        }

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        return ApiResults.NoContent();
    }

    internal static ProjectId ProjectOf(ITenantContext tenant) =>
        tenant.ProjectId ?? throw new InvalidOperationException("RequiresProject sets the project before the handler runs.");

    internal static ProblemResult NotFound(string key) => EmailErrors.TopicNotFound.Problem($"The project has no topic with the key {key}.");

    internal static ProblemResult AgentRefused() =>
        AccessErrors.AgentApprovalRequired.Problem("A person or a server key must do this, since it mails or forgets real users. An agent may dry run it.");

    internal static string? StringKey(System.Text.Json.JsonElement key) =>
        key.ValueKind == System.Text.Json.JsonValueKind.String ? key.GetString() : throw PageRequest.InvalidCursor();

    private static string LocationBase(ITenantContext tenant) => tenant.Actor.Type == ActorType.Account ? "/v1/email/topics" : "/v1/topics";

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Email topic {TopicId} {Change} in project {ProjectId}")]
        public static partial void Changed(ILogger logger, string change, EmailTopicId topicId, ProjectId projectId);
    }
}
