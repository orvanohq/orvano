using System.ComponentModel.DataAnnotations;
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
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Jobs;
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

/// <summary>An email to some of the project's users or to everyone subscribed to a topic. Send exactly one of <c>user_ids</c> and <c>topic</c>.</summary>
internal sealed class SendEmailRequest
{
    /// <summary>1 to 500 distinct user IDs (<c>usr_</c>) of the project's users. A send to users ignores topics and opt outs: use it for mail the users expect, such as receipts.</summary>
    public IReadOnlyList<UserId>? UserIds { get; init; }

    /// <summary>A topic's key: the email goes to every user subscribed to it now, with an unsubscribe link.</summary>
    public string? Topic { get; init; }

    /// <summary>The subject, 1 to 200 characters on one line. May use <c>{{app_name}}</c>, <c>{{email}}</c>, and in a topic send <c>{{topic_name}}</c> and <c>{{unsubscribe_url}}</c>.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Subject { get; init; }

    /// <summary>The plain text body, 1 to 50,000 characters, with the same variables.</summary>
    [Required(AllowEmptyStrings = true)]
    public required string Text { get; init; }

    /// <summary>The HTML body, 1 to 100,000 characters, with the same variables (HTML encoded). Leave it out for a text only email.</summary>
    public string? Html { get; init; }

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
/// <param name="Subject">The subject as written, before variables.</param>
/// <param name="Status"><c>queued</c> until each recipient has an email, then <c>sending</c> while any is queued, then <c>done</c>.</param>
/// <param name="Error">Why the fan out stopped early, or <see langword="null"/>.</param>
/// <param name="Recipients">The counts.</param>
/// <param name="CreatedAt">When it was sent.</param>
/// <param name="UpdatedAt">When its fan out last moved.</param>
internal sealed record EmailSend(EmailSendId Id, string? Topic, IReadOnlyList<UserId>? UserIds, string Subject, string Status, string? Error,
    EmailSendRecipients Recipients, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static EmailSend From(SendRecord send, SendCounts counts)
    {
        ArgumentNullException.ThrowIfNull(send);
        ArgumentNullException.ThrowIfNull(counts);
        var status = !send.Expanded ? "queued" : counts.Queued > 0 ? "sending" : "done";
        return new EmailSend(send.Id, send.TopicKey, send.UserIds?.Select(UserId.From).ToList(), send.Subject, status, send.Error,
            new EmailSendRecipients(send.Estimated, counts.Queued, counts.Sent, counts.Failed, send.Skipped + counts.Skipped), send.CreatedAt, send.UpdatedAt);
    }
}

/// <summary>Names the logger of the send endpoints.</summary>
internal sealed class SendEndpointsLog;

/// <summary>
/// Sending (spec 0054, AC-10 to AC-13 and AC-17), mapped twice: on <c>/v1/emails</c> as <c>server</c> operations
/// (<c>email.send</c>, <c>email.list_sends</c>, <c>email.get_send</c>) and on <c>/v1/email/sends</c> as <c>management</c>
/// operations (<c>email_send.*</c>).
/// </summary>
internal static partial class SendEndpoints
{
    public const int MaxUsers = 500;

    private static readonly ErrorDefinition[] ProjectCodes = [ProjectErrors.ProjectRequired, ProjectErrors.ProjectNotFound];

    private static readonly ErrorDefinition[] SendCodes =
        [.. ProjectCodes, EmailErrors.TopicNotFound, EmailErrors.RecipientNotFound, EmailErrors.SmtpNotConfigured, EmailErrors.SendLimitReached];

    public static void MapServer(RouteGroupBuilder emails)
    {
        emails.MapPost("", CreateAsync).RequiresScope(ApiScopes.EmailWrite)
            .WithName("email.send")
            .WithSummary("Send an email to some of the project's users or to a topic's subscribers. It is queued; each email goes out in the background. An agent may only dry run it.")
            .WithErrors([.. SendCodes, AccessErrors.AgentApprovalRequired]);
        emails.MapGet("", ListAsync).RequiresScope(ApiScopes.EmailRead)
            .WithName("email.list_sends").WithSummary("List the project's sends, newest first, with their counts.").WithErrors(ProjectCodes);
        emails.MapGet("/{send_id}", GetAsync).RequiresScope(ApiScopes.EmailRead)
            .WithName("email.get_send").WithSummary("Get one send and how its emails stand.").WithErrors([.. ProjectCodes, EmailErrors.SendNotFound]);
    }

    public static void MapManagement(RouteGroupBuilder sends)
    {
        sends.MapPost("", CreateAsync).RequiresRole(ApiRole.Developer)
            .WithName("email_send.create")
            .WithSummary("Send an email to some of the project's users or to a topic's subscribers. It is queued; each email goes out in the background.")
            .WithErrors([.. SendCodes, AccessErrors.CsrfFailed]);
        sends.MapGet("", ListAsync).RequiresRole(ApiRole.Viewer)
            .WithName("email_send.list").WithSummary("List the project's sends, newest first, with their counts.").WithErrors(ProjectCodes);
        sends.MapGet("/{send_id}", GetAsync).RequiresRole(ApiRole.Viewer)
            .WithName("email_send.get").WithSummary("Get one send and how its emails stand.").WithErrors([.. ProjectCodes, EmailErrors.SendNotFound]);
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

        SendContent.Check(request.Subject, request.Text, request.Html, request.ReplyTo, topicSend, errors, out var replyTo);
        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        // AC-13: mailing real people cannot be rolled back, so an agent only dry runs.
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

        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false))
        {
            return ProjectErrors.ProjectNotFound.Problem($"The project {project} no longer exists.");
        }

        await EmailSql.LockAsync(connection, transaction, SendStore.LockName(project), cancellationToken).ConfigureAwait(false);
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
        var window = await SendStore.WindowAsync(connection, transaction, project, now - DailyLimit.Window, cancellationToken).ConfigureAwait(false);
        if (DailyLimit.Refusal(window, estimated, limit) is { } refusal)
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

        var send = new SendRecord(EmailSendId.New(), topic?.Id, topic?.Key, userIds, request.Subject, request.Text, request.Html, replyTo, estimated,
            Expanded: estimated == 0, null, 0, null, now, now);
        await SendStore.InsertAsync(connection, transaction, project, send, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, EmailSendCreated.Definition, tenant.OrganizationId, project, null,
            new EmailSendCreated(project, send.Id, send.TopicKey, userIds?.Length, estimated), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(EmailSendCreated.Type, "email_send", send.Id.ToString(),
            AuditDiff.Of(null, [("topic", send.TopicKey), ("user_count", userIds?.Length), ("estimated", estimated), ("subject", send.Subject)]),
            tenant.OrganizationId, project, now), cancellationToken).ConfigureAwait(false);
        if (!send.Expanded)
        {
            await queue.EnqueueAsync(connection, transaction, EmailJobs.ExpandSend, new ExpandSendPayload(send.Id, project),
                new EnqueueOptions { DedupeKey = $"email.expand_send:{send.Id}", OrganizationId = tenant.OrganizationId, ProjectId = project },
                cancellationToken).ConfigureAwait(false);
        }

        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            metrics.Recipients(topicSend ? "topic" : "users", estimated);
            Log.Created(logger, send.Id, project, estimated);
        }

        var location = tenant.Actor.Type == ActorType.Account ? $"/v1/email/sends/{send.Id}" : $"/v1/emails/{send.Id}";
        return ApiResults.Created(location, EmailSend.From(send, SendCounts.None));
    }

    private static async Task<Ok<Page<EmailSend>>> ListAsync(PageRequest page, ITenantContext tenant, NpgsqlDataSource database, CancellationToken cancellationToken)
    {
        (DateTimeOffset, Guid)? before = null;
        if (page.AfterKeys(2) is { } keys)
        {
            if (keys[0].ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(keys[0].GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                || keys[1].ValueKind != JsonValueKind.String
                || !EmailSendId.TryParse(keys[1].GetString(), null, out var id))
            {
                throw PageRequest.InvalidCursor();
            }

            before = (at, id.Value);
        }

        var project = TopicEndpoints.ProjectOf(tenant);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, project, cancellationToken).ConfigureAwait(false);
        var sends = await SendStore.ListAsync(connection, transaction, project, before, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        var counts = await EmailMessageStore.CountSendsAsync(connection, transaction, [.. sends.Select(s => s.Id.Value)], cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. sends.Select(s => EmailSend.From(s, counts.GetValueOrDefault(s.Id.Value) ?? SendCounts.None))],
            s => [s.CreatedAt, s.Id.ToString()]));
    }

    private static async Task<Results<Ok<EmailSend>, ProblemResult>> GetAsync([FromRoute(Name = "send_id")] string sendId, ITenantContext tenant, NpgsqlDataSource database,
        CancellationToken cancellationToken)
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
        return TypedResults.Ok(EmailSend.From(send, counts.GetValueOrDefault(send.Id.Value) ?? SendCounts.None));
    }

    private static ProblemResult NotFound(string id) => EmailErrors.SendNotFound.Problem($"The project has no send {id}.");

    private static partial class Log
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Send {SendId} created in project {ProjectId} for an estimated {Estimated} recipients")]
        public static partial void Created(ILogger logger, EmailSendId sendId, ProjectId projectId, int estimated);

        [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "A send in project {ProjectId} was refused by the daily recipient limit")]
        public static partial void Refused(ILogger logger, ProjectId projectId);
    }
}

/// <summary>The daily recipient limit of spec 0054 (AC-12).</summary>
internal static class DailyLimit
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <summary>
    /// The refusal detail when <paramref name="estimated"/> more recipients would pass <paramref name="limit"/>, else
    /// <see langword="null"/>. Walks the counted sends oldest first, dropping each one's estimate, and names when the
    /// first one that makes room leaves the window.
    /// </summary>
    public static string? Refusal(IReadOnlyList<(DateTimeOffset CreatedAt, int Estimated)> window, int estimated, int limit)
    {
        ArgumentNullException.ThrowIfNull(window);
        long used = window.Sum(w => (long)w.Estimated);
        if (used + estimated <= limit)
        {
            return null;
        }

        if (estimated > limit)
        {
            return $"This send is larger than the daily limit of {limit:N0} recipients.";
        }

        foreach (var (createdAt, count) in window)
        {
            used -= count;
            if (used + estimated <= limit)
            {
                var at = (createdAt + Window).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
                return $"The project may send to {limit:N0} recipients in any 24 hours. Room for this send frees up at {at}.";
            }
        }

        return $"The project may send to {limit:N0} recipients in any 24 hours.";
    }
}
