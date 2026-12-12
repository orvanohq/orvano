using System.Globalization;
using System.Text.Json;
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
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Email.AppTemplates;
using Orvano.Modules.Email.AuthEmails;
using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Persistence;
using Orvano.Modules.Email.Smtp;
using Orvano.Modules.Email.Topics;
using Orvano.Wire;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Email.Sends;

/// <summary>
/// An email to some of the project's users or to everyone subscribed to a topic. Send exactly one of <c>user_ids</c> and
/// <c>topic</c>, and exactly one of <c>template</c> and inline content (<c>subject</c> and <c>text</c>, optional <c>html</c>).
/// </summary>
internal sealed class SendEmailRequest
{
    /// <summary>1 to 500 distinct user IDs (<c>usr_</c>) of the project's users. A send to users ignores topics and opt outs: use it for mail the users expect, such as receipts.</summary>
    public IReadOnlyList<UserId>? UserIds { get; init; }

    /// <summary>A topic's key: the email goes to every user subscribed to it at <c>send_at</c>, with an unsubscribe link.</summary>
    public string? Topic { get; init; }

    /// <summary>A template's key: the send copies its subject, text and HTML now, so a later edit changes nothing about this send.</summary>
    public string? Template { get; init; }

    /// <summary>The subject, 1 to 200 characters on one line. May use <c>{{app_name}}</c>, <c>{{email}}</c>, in a topic send <c>{{topic_name}}</c> and <c>{{unsubscribe_url}}</c>, and your own variables.</summary>
    public string? Subject { get; init; }

    /// <summary>The plain text body, 1 to 50,000 characters, with the same variables.</summary>
    public string? Text { get; init; }

    /// <summary>The HTML body, 1 to 100,000 characters, with the same variables (HTML encoded). Leave it out for a text only email.</summary>
    public string? Html { get; init; }

    /// <summary>A value for each custom variable the content uses, such as <c>{"order_id": "1042"}</c>: the same for every recipient.</summary>
    public EmailVariables? Variables { get; init; }

    /// <summary>When to send it: a time after now and at most 30 days ahead. Leave it out to send now.</summary>
    public DateTimeOffset? SendAt { get; init; }

    /// <summary>The address replies go to, or leave it out for the from address.</summary>
    public string? ReplyTo { get; init; }
}

/// <summary>How a send's recipients stand.</summary>
/// <param name="Estimated">The recipients counted when it was sent, against the daily limit.</param>
/// <param name="Queued">Emails waiting or retrying.</param>
/// <param name="Sent">Emails the SMTP server accepted.</param>
/// <param name="Failed">Emails that will not be sent.</param>
/// <param name="Skipped">Users who got nothing: no address, blocked or gone, or who left the topic before their email went.</param>
internal sealed record EmailSendRecipients(int Estimated, int Queued, int Sent, int Failed, int Skipped);

/// <summary>One send and how its emails stand.</summary>
/// <param name="Id">The send's ID.</param>
/// <param name="Topic">The topic's key for a topic send, else <see langword="null"/>.</param>
/// <param name="UserIds">The users of a send to users, else <see langword="null"/>.</param>
/// <param name="Template">The template's key when the send used one, else <see langword="null"/>. The send keeps its own copy.</param>
/// <param name="Subject">The subject as written, before variables.</param>
/// <param name="Status"><c>scheduled</c> until <c>send_at</c>, <c>queued</c> until each recipient has an email, then <c>sending</c> while any is queued, then <c>done</c>; or <c>canceled</c>.</param>
/// <param name="Error">Why it was canceled or the fan out stopped early, or <see langword="null"/>.</param>
/// <param name="Recipients">The counts.</param>
/// <param name="SendAt">When it goes out (or went out): the moment it was made, or the time it was scheduled for.</param>
/// <param name="CanceledAt">When it was canceled, or <see langword="null"/>.</param>
/// <param name="CreatedAt">When it was made.</param>
/// <param name="UpdatedAt">When it last changed.</param>
internal sealed record EmailSend(EmailSendId Id, string? Topic, IReadOnlyList<UserId>? UserIds, string? Template, string Subject, string Status, string? Error,
    EmailSendRecipients Recipients, DateTimeOffset SendAt, DateTimeOffset? CanceledAt, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static EmailSend From(SendRecord send, SendCounts counts, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(counts);
        return new EmailSend(send.Id, send.TopicKey, send.UserIds?.Select(UserId.From).ToList(), send.TemplateKey, send.Subject, send.StatusAt(now, counts.Queued),
            send.Error, new EmailSendRecipients(send.Estimated, counts.Queued, counts.Sent, counts.Failed, send.Skipped + counts.Skipped), send.SendAt,
            send.CanceledAt, send.CreatedAt, send.UpdatedAt);
    }
}

/// <summary>One recipient's email of a send, without its address.</summary>
/// <param name="Id">The email's ID.</param>
/// <param name="UserId">The end user it is for.</param>
/// <param name="Status"><c>queued</c> (waiting or retrying), <c>sent</c> (the SMTP server accepted it), <c>failed</c> (no more tries) or <c>skipped</c> (not sent: no address, blocked, or the user left the topic).</param>
/// <param name="Attempts">How many SMTP sends were tried.</param>
/// <param name="Error">The last SMTP error, with the recipient's address replaced by <c>&lt;recipient&gt;</c>, or <see langword="null"/>.</param>
/// <param name="CreatedAt">When it was queued.</param>
/// <param name="UpdatedAt">When its status last changed.</param>
/// <param name="SentAt">When the SMTP server accepted it, or <see langword="null"/>.</param>
internal sealed record EmailSendMessage(EmailId Id, UserId? UserId, string Status, int Attempts, string? Error, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    DateTimeOffset? SentAt)
{
    public static EmailSendMessage From(Messages.EmailMessageRow row) => new(row.Id, row.UserId, row.Status, row.Attempts, row.Error, row.CreatedAt, row.UpdatedAt, row.SentAt);
}

/// <summary>Names the logger of the send endpoints.</summary>
internal sealed class SendEndpointsLog;

/// <summary>
/// Sending (spec 0054, AC-10 to AC-13 and AC-17; spec 0056, AC-5 to AC-15), mapped twice: on <c>/v1/emails</c> as
/// <c>server</c> operations (<c>email.*</c>) and on <c>/v1/email/sends</c> as <c>management</c> operations (<c>email_send.*</c>).
/// </summary>
internal static partial class SendEndpoints
{
    public const int MaxUsers = 500;

    /// <summary>How far ahead a send may be scheduled (spec 0056, AC-9).</summary>
    public static readonly TimeSpan MaxAhead = TimeSpan.FromDays(30);

    public const string CanceledByCaller = "The send was canceled.";

    private static readonly ErrorDefinition[] ProjectCodes = [ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound];

    private static readonly ErrorDefinition[] SendCodes =
    [
        .. ProjectCodes, EmailErrors.TopicNotFound, EmailErrors.TemplateNotFound, EmailErrors.RecipientNotFound, EmailErrors.SmtpNotConfigured,
        EmailErrors.SendLimitReached,
    ];

    private static readonly ErrorDefinition[] CancelCodes = [.. ProjectCodes, EmailErrors.SendNotFound, EmailErrors.SendNotCancelable];

    public static void MapServer(RouteGroupBuilder emails)
    {
        emails.MapPost("", CreateAsync).RequiresScope(ApiScopes.EmailWrite)
            .WithName("email.send")
            .WithSummary("Send an email to some of the project's users or to a topic's subscribers, now or at send_at, with a template or your own content. It is queued; each email goes out in the background. An agent may only dry run it.")
            .WithErrors([.. SendCodes, AccessErrors.AgentApprovalRequired]);
        emails.MapGet("", ListAsync).RequiresScope(ApiScopes.EmailRead)
            .WithName("email.list_sends").WithSummary("List the project's sends, newest first, with their counts.").WithErrors(ProjectCodes);
        emails.MapGet("/{send_id}", GetAsync).RequiresScope(ApiScopes.EmailRead)
            .WithName("email.get_send").WithSummary("Get one send and how its emails stand.").WithErrors([.. ProjectCodes, EmailErrors.SendNotFound]);
        emails.MapPost("/{send_id}/cancel", CancelAsync).RequiresScope(ApiScopes.EmailWrite)
            .WithName("email.cancel_send").WithSummary("Cancel a send that has not started, such as a scheduled one. A canceled send stays canceled.")
            .WithErrors(CancelCodes);
        emails.MapGet("/{send_id}/messages", ListMessagesAsync).RequiresScope(ApiScopes.EmailRead)
            .WithName("email.list_messages").WithSummary("List one send's emails, newest first, by user ID with their status and the last SMTP error. No addresses.")
            .WithErrors([.. ProjectCodes, EmailErrors.SendNotFound]);
    }

    public static void MapManagement(RouteGroupBuilder sends)
    {
        sends.MapPost("", CreateAsync).RequiresRole(ApiRole.Developer)
            .WithName("email_send.create")
            .WithSummary("Send an email to some of the project's users or to a topic's subscribers, now or at send_at, with a template or your own content. It is queued; each email goes out in the background.")
            .WithErrors([.. SendCodes, AccessErrors.CsrfFailed]);
        sends.MapGet("", ListAsync).RequiresRole(ApiRole.Viewer)
            .WithName("email_send.list").WithSummary("List the project's sends, newest first, with their counts.").WithErrors(ProjectCodes);
        sends.MapGet("/{send_id}", GetAsync).RequiresRole(ApiRole.Viewer)
            .WithName("email_send.get").WithSummary("Get one send and how its emails stand.").WithErrors([.. ProjectCodes, EmailErrors.SendNotFound]);
        sends.MapPost("/{send_id}/cancel", CancelAsync).RequiresRole(ApiRole.Developer)
            .WithName("email_send.cancel").WithSummary("Cancel a send that has not started, such as a scheduled one. A canceled send stays canceled.")
            .WithErrors([.. CancelCodes, AccessErrors.CsrfFailed]);
    }

    private static async Task<Results<Created<EmailSend>, ProblemResult>> CreateAsync(
        SendEmailRequest request,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IProjectDirectory projects,
        IEndUserDirectory users,
        IJobQueue queue,
        IOutboxWriter outbox,
        IAuditWriter audit,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        IOptions<EmailOptions> options,
        EmailMetrics metrics,
        TimeProvider time,
        ILogger<SendEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var now = time.GetUtcNow();
        var errors = new List<FieldError>();
        var topicSend = request.Topic is not null;
        if (topicSend == (request.UserIds is not null))
        {
            errors.Add(new FieldError("body", "user_ids", "target_required", "Send exactly one of user_ids and topic."));
        }

        Guid[]? userIds = null;
        if (request.UserIds is { } ids)
        {
            if (ids.Count is < 1 or > MaxUsers)
            {
                errors.Add(new FieldError("body", "user_ids", "invalid_length", $"user_ids holds 1 to {MaxUsers} user IDs."));
            }
            else if (ids.Distinct().Count() != ids.Count)
            {
                errors.Add(new FieldError("body", "user_ids", "duplicate", "user_ids holds each user once."));
            }
            else
            {
                userIds = [.. ids.Select(i => i.Value)];
            }
        }

        if (request.Topic is { } key && !TopicRules.IsKey(key))
        {
            errors.Add(new FieldError("body", "topic", "invalid_format", "A topic key is 1 to 63 of a to z, 0 to 9, _ and -, starting with a letter or digit."));
        }

        // AC-5: exactly one content source.
        string? replyTo;
        if (request.Template is { } templateKey)
        {
            if (request.Subject is not null || request.Text is not null || request.Html is not null)
            {
                errors.Add(new FieldError("body", "template", "content_conflict", "Send either a template or subject and text, not both."));
            }
            else if (!TopicRules.IsKey(templateKey))
            {
                errors.Add(new FieldError("body", "template", "invalid_format", "A template key is 1 to 63 of a to z, 0 to 9, _ and -, starting with a letter or digit."));
            }

            SendContent.CheckReplyTo(request.ReplyTo, errors, out replyTo);
        }
        else
        {
            SendContent.Check(request.Subject, request.Text, request.Html, request.ReplyTo, topicSend, errors, out replyTo);
        }

        // AC-7: the shape of every entry is checked whether or not the content uses it.
        var given = SendVariables.Check(request.Variables, errors);
        Dictionary<string, string>? used = null;
        if (request.Template is null && errors.Count == 0)
        {
            used = SendVariables.Used(given, AppTemplateRules.CustomNames(request.Subject, request.Text, request.Html), errors);
        }

        // AC-9: one clock read; a schedule is after it and at most 30 days ahead.
        var sendAt = now;
        if (request.SendAt is { } at)
        {
            if (at <= now)
            {
                errors.Add(new FieldError("body", "send_at", "in_past", "send_at must be in the future. Leave it out to send now."));
            }
            else if (at > now + MaxAhead)
            {
                errors.Add(new FieldError("body", "send_at", "too_far", "send_at must be at most 30 days ahead."));
            }
            else
            {
                sendAt = at.ToUniversalTime();
            }
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        // Spec 0054, AC-13: mailing real people cannot be rolled back, so an agent only dry runs, scheduled or not.
        if (tenant.Actor.Type == ActorType.Agent && !dryRun.Active)
        {
            return TopicEndpoints.AgentRefused();
        }

        var project = TopicEndpoints.ProjectOf(tenant);
        if (request.UserIds is { } wanted)
        {
            var found = await users.FindRecipientsAsync(project, [.. wanted], cancellationToken).ConfigureAwait(false);
            var known = found.Select(f => f.UserId).ToHashSet();
            var missing = wanted.Where(u => !known.Contains(u)).ToList();
            if (missing.Count > 0)
            {
                return EmailErrors.RecipientNotFound.Problem($"Not users of this project: {string.Join(", ", missing)}.");
            }
        }

        if (await EffectiveSmtp.ReadAsync(database, project, cancellationToken).ConfigureAwait(false) is null)
        {
            return EmailErrors.SmtpNotConfigured.Problem("Neither this project nor the instance has SMTP settings.",
                "An admin saves SMTP settings on the project's Email page, SMTP tab, or in Instance settings, Email.");
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {project} no longer exists.");
        }

        await EmailSql.LockAsync(connection, transaction, SendStore.LockName(project), cancellationToken).ConfigureAwait(false);

        // AC-6: a template's content is copied into the send now.
        string subject, text;
        string? html;
        if (request.Template is { } wantedTemplate)
        {
            var template = await AppTemplateStore.FindAsync(connection, transaction, project, wantedTemplate, "FOR SHARE", cancellationToken).ConfigureAwait(false);
            if (template is null)
            {
                return AppTemplateEndpoints.NotFound(wantedTemplate);
            }

            if (!topicSend && template.TopicOnly)
            {
                errors.Add(new FieldError("body", "template", "topic_only",
                    $"The template {template.Key} uses {{{{topic_name}}}} or {{{{unsubscribe_url}}}}, so only a topic send may use it."));
            }
            else
            {
                used = SendVariables.Used(given, template.Variables, errors);
            }

            if (errors.Count > 0)
            {
                return PlatformErrors.ValidationFailed.Problem([.. errors]);
            }

            (subject, text, html) = (template.Subject, template.Text, template.Html);
        }
        else
        {
            (subject, text, html) = (request.Subject!, request.Text!, request.Html);
        }

        Topic? topic = null;
        int estimated;
        if (request.Topic is { } topicKey)
        {
            topic = await TopicStore.FindAsync(connection, transaction, project, topicKey, "FOR SHARE", cancellationToken).ConfigureAwait(false);
            if (topic is null)
            {
                return TopicEndpoints.NotFound(topicKey);
            }

            estimated = await SubscriptionStore.CountSubscribedAsync(connection, transaction, topic.Id, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            estimated = userIds!.Length;
        }

        var limit = options.Value.Sending.DailyRecipientLimit;
        var window = await SendStore.WindowAsync(connection, transaction, project, sendAt, null, cancellationToken).ConfigureAwait(false);
        if (DailyLimit.Refusal(window, sendAt, estimated, limit, sendNow: request.SendAt is null) is { } refusal)
        {
            if (!dryRun.Active)
            {
                Log.Refused(logger, project);
            }

            return EmailErrors.SendLimitReached.Problem(refusal);
        }

        if (userIds is not null)
        {
            Array.Sort(userIds);
        }

        // The creator, checked again when the send is due (AC-11). An agent reaches here only in a dry run, which
        // rolls back; any other actor here is a bug, never a silent send.
        var (createdByType, createdById) = tenant.Actor switch
        {
            { Type: ActorType.ApiKey, Id: { } keyId } => ("api_key", keyId),
            { Type: ActorType.Function, Id: { } functionId } => ("function", functionId),
            { Type: ActorType.Account, Id: { } accountId } => ("account", accountId),
            { Type: ActorType.Agent } when dryRun.Active => ("api_key", Guid.Empty),
            _ => throw new InvalidOperationException($"A send cannot be made by a {tenant.Actor.Type} actor."),
        };

        var send = new SendRecord(EmailSendId.New(), topic?.Id, topic?.Key, userIds, subject, request.Template, replyTo, estimated, Expanded: false, null, 0, null,
            sendAt, null, null, createdByType, createdById, now, now);
        await SendStore.InsertAsync(connection, transaction, project, new NewSend(send, text, html, SendVariables.ToJson(used)), cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, EmailSendCreated.Definition, tenant.OrganizationId, project, null,
            new EmailSendCreated(project, send.Id, send.TopicKey, userIds?.Length, estimated, send.TemplateKey, sendAt), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(EmailSendCreated.Type, "email_send", send.Id.ToString(),
            AuditDiff.Of(null, [("topic", send.TopicKey), ("user_count", userIds?.Length), ("estimated", estimated), ("subject", send.Subject),
                ("template", send.TemplateKey), ("send_at", sendAt)]),
            tenant.OrganizationId, project, now), cancellationToken).ConfigureAwait(false);

        // AC-9: every send gets its fan out job at its time; the job starts with the dispatch check (AC-11).
        await queue.EnqueueAsync(connection, transaction, EmailJobs.ExpandSend, new ExpandSendPayload(send.Id, project),
            new EnqueueOptions { RunAt = sendAt, DedupeKey = $"email.expand_send:{send.Id}", OrganizationId = tenant.OrganizationId, ProjectId = project },
            cancellationToken).ConfigureAwait(false);

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            metrics.Recipients(topicSend ? "topic" : "users", estimated, request.SendAt is not null);
            Log.Created(logger, send.Id, project, estimated);
        }

        var location = tenant.Actor.Type == ActorType.Account ? $"/v1/email/sends/{send.Id}" : $"/v1/emails/{send.Id}";
        return ApiResults.Created(location, EmailSend.From(send, SendCounts.None, now));
    }

    private static async Task<Ok<Page<EmailSend>>> ListAsync(PageRequest page, ITenantContext tenant, NpgsqlDataSource database, TimeProvider time,
        CancellationToken cancellationToken)
    {
        var before = TimeAndId<EmailSendId>(page);
        var project = TopicEndpoints.ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var sends = await SendStore.ListAsync(connection, transaction, project, before, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        var counts = await EmailMessageStore.CountSendsAsync(connection, transaction, [.. sends.Select(s => s.Id.Value)], cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        return TypedResults.Ok(page.ToPage([.. sends.Select(s => EmailSend.From(s, counts.GetValueOrDefault(s.Id.Value) ?? SendCounts.None, now))],
            s => [s.CreatedAt, s.Id.ToString()]));
    }

    private static async Task<Results<Ok<EmailSend>, ProblemResult>> GetAsync([FromRoute(Name = "send_id")] string sendId, ITenantContext tenant, NpgsqlDataSource database,
        TimeProvider time, CancellationToken cancellationToken)
    {
        if (!EmailSendId.TryParse(sendId, null, out var id))
        {
            return NotFound(sendId);
        }

        var project = TopicEndpoints.ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var send = await SendStore.FindAsync(connection, transaction, id, "", cancellationToken).ConfigureAwait(false);
        if (send is null)
        {
            return NotFound(sendId);
        }

        var counts = await EmailMessageStore.CountSendsAsync(connection, transaction, [send.Id.Value], cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(EmailSend.From(send, counts.GetValueOrDefault(send.Id.Value) ?? SendCounts.None, time.GetUtcNow()));
    }

    /// <summary>AC-13: cancel a send that has neither been dispatched nor ended. Takes only the row lock, never the send lock.</summary>
    private static async Task<Results<Ok<EmailSend>, ProblemResult>> CancelAsync(
        [FromRoute(Name = "send_id")] string sendId,
        ITenantContext tenant,
        NpgsqlDataSource database,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        EmailMetrics metrics,
        TimeProvider time,
        ILogger<SendEndpointsLog> logger,
        CancellationToken cancellationToken)
    {
        if (!EmailSendId.TryParse(sendId, null, out var id))
        {
            return NotFound(sendId);
        }

        var project = TopicEndpoints.ProjectOf(tenant);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var send = await SendStore.FindAsync(connection, transaction, id, "FOR UPDATE", cancellationToken).ConfigureAwait(false);
        if (send is null)
        {
            return NotFound(sendId);
        }

        if (send.CanceledAt is not null)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(EmailSend.From(send, SendCounts.None, now));
        }

        if (send.DispatchedAt is not null || send.Expanded)
        {
            return EmailErrors.SendNotCancelable.Problem($"The send {send.Id} has already started.");
        }

        var counts = await EmailMessageStore.CountSendsAsync(connection, transaction, [send.Id.Value], cancellationToken).ConfigureAwait(false);
        var before = send.StatusAt(now, 0);
        await SendStore.CancelAsync(connection, transaction, send.Id, CanceledByCaller, now, cancellationToken).ConfigureAwait(false);
        var canceled = send with { CanceledAt = now, Error = CanceledByCaller, UpdatedAt = now };
        await SendCancel.WriteAsync(connection, transaction, outbox, audit, tenant.OrganizationId, project, send.Id, before, SendCancel.Caller, now, cancellationToken)
            .ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            metrics.Canceled(SendCancel.Caller);
            Log.Canceled(logger, send.Id, project, SendCancel.Caller);
        }

        return TypedResults.Ok(EmailSend.From(canceled, counts.GetValueOrDefault(send.Id.Value) ?? SendCounts.None, now));
    }

    /// <summary>AC-15: one send's messages, newest first, without addresses.</summary>
    private static async Task<Results<Ok<Page<EmailSendMessage>>, ProblemResult>> ListMessagesAsync(
        [FromRoute(Name = "send_id")] string sendId,
        [System.ComponentModel.Description("Only emails in this status: queued, sent, failed or skipped.")]
        [FromQuery(Name = "status")] string? status,
        PageRequest page,
        ITenantContext tenant,
        NpgsqlDataSource database,
        CancellationToken cancellationToken)
    {
        if (status is not null && !EmailStatus.All.Contains(status))
        {
            return PlatformErrors.ValidationFailed.Problem([new FieldError("query", "status", "invalid", "status is queued, sent, failed or skipped.")]);
        }

        var before = TimeAndId<EmailId>(page);
        if (!EmailSendId.TryParse(sendId, null, out var id))
        {
            return NotFound(sendId);
        }

        var project = TopicEndpoints.ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        if (await SendStore.FindAsync(connection, transaction, id, "", cancellationToken).ConfigureAwait(false) is null)
        {
            return NotFound(sendId);
        }

        var rows = await EmailMessageStore.ListAsync(connection, transaction, project, status, "send", before, page.Limit + 1, cancellationToken, id)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. rows.Select(EmailSendMessage.From)], m => [m.CreatedAt, m.Id.ToString()]));
    }

    private static (DateTimeOffset, Guid)? TimeAndId<T>(PageRequest page)
        where T : struct, IOrvanoId<T>
    {
        if (page.AfterKeys(2) is not { } keys)
        {
            return null;
        }

        if (keys[0].ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(keys[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            || keys[1].ValueKind != JsonValueKind.String
            || !T.TryParse(keys[1].GetString(), null, out var id))
        {
            throw PageRequest.InvalidCursor();
        }

        return (at, id.Value);
    }

    private static ProblemResult NotFound(string id) => EmailErrors.SendNotFound.Problem($"The project has no send {id}.");

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Send {SendId} created in project {ProjectId} for an estimated {Estimated} recipients")]
        public static partial void Created(ILogger logger, EmailSendId sendId, ProjectId projectId, int estimated);

        [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "A send in project {ProjectId} was refused by the daily recipient limit")]
        public static partial void Refused(ILogger logger, ProjectId projectId);

        [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "Send {SendId} in project {ProjectId} was canceled ({Reason})")]
        public static partial void Canceled(ILogger logger, EmailSendId sendId, ProjectId projectId, string reason);
    }
}

/// <summary>The event and audit row of a canceled send (spec 0056, AC-11 and AC-13), shared by the cancel endpoints and the dispatch.</summary>
internal static class SendCancel
{
    public const string Caller = "caller";
    public const string CreatorLostAccess = "creator_lost_access";
    public const string LimitReached = "limit_reached";
    public const string TooLate = "too_late";
    public const string DispatchFailed = "dispatch_failed";

    public static async Task WriteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IOutboxWriter outbox, IAuditWriter audit, OrganizationId? organization,
        ProjectId project, EmailSendId send, string statusBefore, string reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(audit);
        await outbox.WriteAsync(connection, transaction, EmailSendCanceled.Definition, organization, project, null,
            new EmailSendCanceled(project, send, reason), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(EmailSendCanceled.Type, "email_send", send.ToString(),
            AuditDiff.Of([("status", statusBefore), ("reason", null)], [("status", "canceled"), ("reason", reason)]), organization, project, now),
            cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>The daily recipient limit of spec 0054 (AC-12), counted by <c>send_at</c> (spec 0056, AC-10).</summary>
internal static class DailyLimit
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <summary>
    /// The refusal detail when a send of <paramref name="estimated"/> recipients at <paramref name="sendAt"/> would make
    /// some window <c>[t, t + 24h)</c> holding it pass <paramref name="limit"/>, else <see langword="null"/>.
    /// <paramref name="others"/> are the other sends not canceled within 24 hours either side, oldest first. Only windows
    /// starting at a send in <c>(send_at − 24h, send_at]</c> need checking: any other window holding <c>send_at</c> slides
    /// right to such a start without losing a send.
    /// </summary>
    public static string? Refusal(IReadOnlyList<(DateTimeOffset SendAt, int Estimated)> others, DateTimeOffset sendAt, int estimated, int limit, bool sendNow)
    {
        ArgumentNullException.ThrowIfNull(others);
        if (estimated > limit)
        {
            return $"This send is larger than the daily limit of {limit:N0} recipients.";
        }

        long fullest = 0;
        foreach (var start in others.Select(o => o.SendAt).Where(t => t > sendAt - Window && t <= sendAt).Append(sendAt))
        {
            fullest = Math.Max(fullest, others.Where(o => o.SendAt >= start && o.SendAt < start + Window).Sum(o => (long)o.Estimated));
        }

        if (fullest + estimated <= limit)
        {
            return null;
        }

        var detail = $"The project may send to {limit:N0} recipients in any 24 hours, and sends within 24 hours of {Format(sendAt)} already use {fullest:N0}.";
        // Waiting frees room only when nothing is scheduled within the next 24 hours.
        var ahead = others.Any(o => o.SendAt > sendAt && o.SendAt < sendAt + Window);
        if (sendNow && !ahead)
        {
            // Spec 0054's walk: drop the past sends oldest first until this one fits.
            var past = others.Where(o => o.SendAt > sendAt - Window && o.SendAt <= sendAt).ToList();
            var used = past.Sum(o => (long)o.Estimated);
            foreach (var (at, count) in past)
            {
                used -= count;
                if (used + estimated <= limit)
                {
                    return $"{detail} Room for this send frees up at {Format(at + Window)}.";
                }
            }
        }

        return detail;
    }

    private static string Format(DateTimeOffset time) => time.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
