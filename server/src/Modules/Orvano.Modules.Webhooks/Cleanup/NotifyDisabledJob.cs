using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Jobs;
using Orvano.Modules.Webhooks.Delivery;
using Orvano.Modules.Webhooks.Endpoints;
using Orvano.Modules.Webhooks.Persistence;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Webhooks.Cleanup;

/// <summary>
/// <c>webhooks.notify_disabled</c> (spec 0058, AC-14): emails the first <see cref="MaxRecipients"/> admins of the
/// project's organization that a webhook turned itself off. The directory reads run before any transaction; then, under
/// the endpoint's row lock, it queues the emails only if the endpoint is still off for the same reason since the same
/// time and no notice went out, and records <c>disabled_notified_at</c> (no event: the named exception of AC-22).
/// </summary>
internal sealed partial class NotifyDisabledJob(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IOrganizationDirectory organizations,
    IMembershipDirectory members,
    IAccountDirectory accounts,
    IAccountEmails emails,
    PublicUrl publicUrl,
    TimeProvider time,
    ILogger<NotifyDisabledJob> logger) : IJobHandler<NotifyDisabledPayload>
{
    /// <summary>The most admins one notice goes to.</summary>
    public const int MaxRecipients = 50;

    /// <summary>How long the email's SMTP retries go on.</summary>
    public static readonly TimeSpan SendWindow = TimeSpan.FromHours(24);

    public async Task HandleAsync(JobContext<NotifyDisabledPayload> job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var (webhookId, projectId, disabledAt) = (job.Payload.WebhookId, job.Payload.ProjectId, job.Payload.DisabledAt);
        if (await projects.FindAsync(projectId, cancellationToken).ConfigureAwait(false) is not { } project
            || await organizations.GetAsync(cancellationToken).ConfigureAwait(false) is not { } organization)
        {
            return;
        }

        var (admins, total) = await members.ListAdminAccountsAsync(project.OrganizationId, MaxRecipients, cancellationToken).ConfigureAwait(false);
        if (total > MaxRecipients)
        {
            LogTooManyAdmins(logger, webhookId, total, MaxRecipients);
        }

        var found = await accounts.GetManyAsync(admins, cancellationToken).ConfigureAwait(false);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        await WebhooksSql.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (await WebhookStore.FindAsync(connection, transaction, projectId, webhookId, forUpdate: true, cancellationToken).ConfigureAwait(false) is not { } row
            || row.Webhook is not { Enabled: false, DisabledReason: EndpointHealth.Failing, DisabledNotifiedAt: null, FailingSince: { } failingSince } webhook
            || webhook.DisabledAt is not { } at || (at - disabledAt).Duration() >= TimeSpan.FromMilliseconds(1))
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var now = time.GetUtcNow();
        var link = publicUrl.Console($"/console/project/webhooks/?project={projectId}&webhook={webhookId}");
        var notice = new WebhookNotice(project.Name, WebhookUrl.Redacted(webhook.Url), failingSince, job.Payload.LastError);
        var sent = 0;
        foreach (var accountId in admins)
        {
            if (!found.TryGetValue(accountId, out var account))
            {
                continue;
            }

            await emails.QueueAsync(connection, transaction, new AccountEmailRequest(AccountEmailKind.WebhookDisabled, account.Email, link, now + SendWindow,
                organization.Name, accountId, null, null, null, notice), cancellationToken).ConfigureAwait(false);
            sent++;
        }

        await WebhookStore.UpdateAsync(connection, transaction, webhook with { DisabledNotifiedAt = now }, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        LogNotified(logger, webhookId, sent);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Webhook {WebhookId} turned itself off; admins emailed: {Count}")]
    private static partial void LogNotified(ILogger logger, WebhookId webhookId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Webhook {WebhookId} turned itself off; the organization has {Total} admins and only the first {Max} were emailed")]
    private static partial void LogTooManyAdmins(ILogger logger, WebhookId webhookId, int total, int max);
}
