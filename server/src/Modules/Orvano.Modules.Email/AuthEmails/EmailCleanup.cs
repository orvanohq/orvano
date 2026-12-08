using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Email.AccountEmails;
using Orvano.Modules.Email.Messages;
using Orvano.Modules.Email.Persistence;
using Orvano.Wire;
using Orvano.Wire.Events;

namespace Orvano.Modules.Email.AuthEmails;

/// <summary>
/// <c>email_projects</c> (spec 0017, AC-16): queues <c>email.forget_project</c> when <c>project.deleted</c> arrives, in
/// the consumer's transaction. Database work only, safe to repeat (one job per project, by dedupe key).
/// </summary>
internal sealed class EmailProjectsConsumer(IJobQueue queue) : IEventConsumer
{
    public string Name => "email_projects";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [ProjectDeleted.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            if (recorded.Event.Type != ProjectDeleted.Type)
            {
                continue;
            }

            var deleted = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.ProjectDeleted)
                ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no project.deleted payload.");
            await queue.EnqueueAsync(context.Connection, context.Transaction, EmailJobs.ForgetProject, new EmailProjectRef(deleted.ProjectId),
                new EnqueueOptions { DedupeKey = $"email.forget_project:{deleted.ProjectId}", OrganizationId = deleted.OrganizationId, ProjectId = deleted.ProjectId },
                cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// <c>email_users</c> (spec 0027, AC-8): when <c>user.deleted</c> arrives, deletes that user's <c>email.messages</c> rows
/// (by user ID, or sent to the payload's address ignoring case) in the consumer's transaction, under the project's wall.
/// Database work only, safe to repeat. A named exception: no event.
/// </summary>
internal sealed class EmailUsersConsumer : IEventConsumer
{
    public string Name => "email_users";

    public IReadOnlyCollection<EventDefinition>? Types { get; } = [UserDeleted.Definition];

    public async Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(context);
        foreach (var recorded in events)
        {
            if (recorded.Event.Type != UserDeleted.Type)
            {
                continue;
            }

            var deleted = recorded.Event.Payload.Deserialize(OrvanoJsonContext.Default.UserDeleted)
                ?? throw new InvalidOperationException($"The event {recorded.Event.Id} has no user.deleted payload.");
            await EmailSql.UseProjectAsync(context.Connection, context.Transaction, deleted.ProjectId, cancellationToken).ConfigureAwait(false);
            await EmailMessageStore.DeleteUserAsync(context.Connection, context.Transaction, deleted.ProjectId, deleted.UserId, deleted.Email, cancellationToken)
                .ConfigureAwait(false);
        }
    }
}

/// <summary>
/// <c>email.forget_project</c>: deletes a deleted project's templates and email rows in one transaction under its wall.
/// No event. It does not hold the project: the project is already gone.
/// </summary>
internal sealed partial class ForgetProjectJob(NpgsqlDataSource database, ILogger<ForgetProjectJob> logger) : IJobHandler<EmailProjectRef>
{
    private const string DeleteTemplates = "DELETE FROM email.auth_templates WHERE project_id = $1";

    public async Task HandleAsync(JobContext<EmailProjectRef> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var projectId = job.Payload.ProjectId;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await EmailSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        int templates;
        await using (var command = new NpgsqlCommand(DeleteTemplates, connection, transaction))
        {
            command.Parameters.Add(EmailSql.Uuid(projectId.Value));
            templates = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var messages = await EmailMessageStore.DeleteProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        LogForgot(logger, projectId, templates, messages);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Forgot project {ProjectId}: {Templates} templates and {Messages} email records")]
    private static partial void LogForgot(ILogger logger, Wire.Ids.ProjectId projectId, int templates, int messages);
}

/// <summary>
/// <c>email.messages.trim</c> (spec 0017, AC-16): daily, for each project under its wall, deletes email rows older than
/// <c>Email:Messages:Retention</c> in batches of 1,000. Rows that old are all final. No event. It also trims
/// <c>email.account_messages</c> (spec 0024, AC-9) after the longer of the retention and 31 days, so a record outlives
/// any invitation.
/// </summary>
internal sealed partial class TrimMessagesJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IOptions<EmailOptions> options,
    TimeProvider time,
    ILogger<TrimMessagesJob> logger) : IJobHandler<NoPayload>
{
    public async Task HandleAsync(JobContext<NoPayload> job, CancellationToken cancellationToken)
    {
        var cutOff = time.GetUtcNow() - options.Value.Messages.Retention;
        var trimmed = 0;
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        foreach (var project in await projects.ListAsync(cancellationToken).ConfigureAwait(false))
        {
            int deleted;
            do
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await EmailSql.UseProjectAsync(connection, transaction, project.Id, cancellationToken).ConfigureAwait(false);
                deleted = await EmailMessageStore.TrimBatchAsync(connection, transaction, project.Id, cutOff, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                trimmed += deleted;
            }
            while (deleted == EmailMessageStore.TrimBatchSize);
        }

        var accountCutOff = time.GetUtcNow() - (options.Value.Messages.Retention > AccountRetentionFloor ? options.Value.Messages.Retention : AccountRetentionFloor);
        int accountDeleted;
        do
        {
            accountDeleted = await AccountMessageStore.TrimBatchAsync(connection, accountCutOff, cancellationToken).ConfigureAwait(false);
            trimmed += accountDeleted;
        }
        while (accountDeleted == AccountMessageStore.TrimBatchSize);

        LogTrimmed(logger, trimmed);
    }

    /// <summary>The shortest life of an account email record: longer than the longest invitation (30 days).</summary>
    public static readonly TimeSpan AccountRetentionFloor = TimeSpan.FromDays(31);

    [LoggerMessage(Level = LogLevel.Information, Message = "Trimmed {Count} old email records")]
    private static partial void LogTrimmed(ILogger logger, int count);
}
