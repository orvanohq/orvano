using System.Data.Common;
using System.Text.Json;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Email.AuthEmails;
using Orvano.Modules.Email.Smtp;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Email.AccountEmails;

/// <summary>
/// <see cref="IAccountEmails"/> (spec 0024, AC-6): checks the request, seals the link under the instance's data key,
/// and enqueues one <c>email.send_account</c> job in the caller's transaction. No <c>email</c> table is touched.
/// </summary>
internal sealed class AccountEmails(IJobQueue queue, ISecretProtector secrets, NpgsqlDataSource database, TimeProvider time) : IAccountEmails
{
    public const int MaxLinkLength = 2048;

    public const int MaxNameLength = 200;

    public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(30);

    public async Task<EmailId> QueueAsync(DbConnection connection, DbTransaction transaction, AccountEmailRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var npgsqlConnection = connection as NpgsqlConnection ?? throw new ArgumentException("The connection must be an NpgsqlConnection.", nameof(connection));
        var npgsqlTransaction = transaction as NpgsqlTransaction ?? throw new ArgumentException("The transaction must be an NpgsqlTransaction.", nameof(transaction));
        var requestedAt = time.GetUtcNow();
        var to = Check(request, requestedAt);

        var id = EmailId.New();
        var variables = JsonSerializer.Serialize(new SealedLink(request.Link), EmailJsonContext.Default.SealedLink);
        var sealedValue = await secrets.ProtectAsync(SecretScope.Instance, EmailJobs.AccountVariablesPurpose, new SecretValue(variables), id.ToString(), cancellationToken).ConfigureAwait(false);
        var payload = new SendAccountEmailPayload(id, request.Kind.ToName(), to, request.AccountId, request.InvitationId, request.OrganizationName,
            request.InviterName, request.Role, requestedAt, request.ExpiresAt, Convert.ToBase64String(sealedValue),
            request.Webhook is { } notice ? new WebhookNoticePayload(notice.ProjectName, notice.Url, notice.FailingSince, notice.LastError) : null);
        await queue.EnqueueAsync(npgsqlConnection, npgsqlTransaction, EmailJobs.SendAccount, payload, new EnqueueOptions(), cancellationToken).ConfigureAwait(false);
        return id;
    }

    public Task<bool> IsConfiguredAsync(CancellationToken cancellationToken) => SmtpSettingsStore.ExistsAsync(database, cancellationToken);

    public async Task<IReadOnlyDictionary<EmailId, AccountEmailStatus>> GetStatusesAsync(IReadOnlyCollection<EmailId> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        return await AccountMessageStore.StatusesAsync(database, ids, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The rules of AC-6; answers the recipient as checked.</summary>
    internal static string Check(AccountEmailRequest request, DateTimeOffset now)
    {
        if (!EmailAddressRule.TryCheck(request.To, out var to, out var reason))
        {
            throw new ArgumentException($"The recipient is not a valid email address: {reason}", nameof(request));
        }

        if (request.Link is null || request.Link.Length > MaxLinkLength
            || !Uri.TryCreate(request.Link, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException($"An account email needs an absolute http or https link of at most {MaxLinkLength} characters.", nameof(request));
        }

        if (request.ExpiresAt <= now || request.ExpiresAt > now + MaxLifetime)
        {
            throw new ArgumentException("The expiry must be in the next 30 days.", nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.OrganizationName) || request.OrganizationName.Length > MaxNameLength)
        {
            throw new ArgumentException($"An account email needs the organization's name, at most {MaxNameLength} characters.", nameof(request));
        }

        if (request.InviterName is { Length: > MaxNameLength })
        {
            throw new ArgumentException($"The inviter's name is at most {MaxNameLength} characters.", nameof(request));
        }

        switch (request.Kind)
        {
            case AccountEmailKind.Invitation:
                if (request.InvitationId is null || request.Role is not ("admin" or "developer" or "viewer"))
                {
                    throw new ArgumentException("An invitation email needs its invitation ID and a role of admin, developer or viewer.", nameof(request));
                }

                break;
            case AccountEmailKind.PasswordReset:
                if (request.AccountId is null)
                {
                    throw new ArgumentException("A password reset email needs its account ID.", nameof(request));
                }

                break;
            case AccountEmailKind.WebhookDisabled:
                if (request.AccountId is null || request.Webhook is not { } notice
                    || string.IsNullOrWhiteSpace(notice.ProjectName) || notice.ProjectName.Length > MaxNameLength
                    || string.IsNullOrEmpty(notice.Url) || notice.Url.Length > MaxLinkLength
                    || notice.LastError is { Length: > 64 })
                {
                    throw new ArgumentException("A webhook notice needs its account ID, the project's name and the webhook's URL.", nameof(request));
                }

                break;
            default:
                throw new ArgumentException("The kind is not an account email.", nameof(request));
        }

        return to;
    }
}
