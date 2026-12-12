using System.Data.Common;
using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Sends the instance's account emails: invite links and console password resets (spec 0024), and the notice that a
/// webhook turned itself off (spec 0058). Implemented by the Email module; callers queue inside their own transaction
/// and never touch SMTP, templates or retries.
/// </summary>
public interface IAccountEmails
{
    /// <summary>
    /// Queues one account email in the caller's open transaction and returns its ID. It is sent only if the transaction
    /// commits, at least once, with retries until <see cref="AccountEmailRequest.ExpiresAt"/>. The link is sealed under
    /// the instance's data key before it is stored. Writes only the job row, never an <c>email</c> table.
    /// </summary>
    /// <param name="connection">The caller's open connection (Npgsql).</param>
    /// <param name="transaction">The caller's open transaction on it.</param>
    /// <param name="request">The email.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="ArgumentException">The request breaks a rule of spec 0024, AC-6.</exception>
    Task<EmailId> QueueAsync(DbConnection connection, DbTransaction transaction, AccountEmailRequest request, CancellationToken cancellationToken);

    /// <summary>Whether the instance has SMTP settings.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<bool> IsConfiguredAsync(CancellationToken cancellationToken);

    /// <summary>The record of each email that has one; an ID with no record (its job has not run yet) is missing.</summary>
    /// <param name="ids">The emails, at most a page's worth.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyDictionary<EmailId, AccountEmailStatus>> GetStatusesAsync(IReadOnlyCollection<EmailId> ids, CancellationToken cancellationToken);
}

/// <summary>
/// Answers whether an account email's link is still the live one (spec 0024, AC-7). Implemented by the Auth module; the
/// send job asks before every send, so a revoked, used or replaced link is never emailed.
/// </summary>
public interface IAccountEmailLinks
{
    /// <summary>True when an invitation still carries this email ID, or an unexpired reset row does.</summary>
    /// <param name="emailId">The email.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<bool> IsCurrentAsync(EmailId emailId, CancellationToken cancellationToken);
}

/// <summary>
/// One account email. <paramref name="Link"/> is a secret: never log it. An invitation needs
/// <paramref name="InvitationId"/> and <paramref name="Role"/>; a reset needs <paramref name="AccountId"/>; a webhook
/// notice needs <paramref name="AccountId"/> and <paramref name="Webhook"/>.
/// </summary>
/// <param name="Kind">Which email.</param>
/// <param name="To">The recipient (spec 0010's email rule).</param>
/// <param name="Link">The absolute link, at most 2,048 characters.</param>
/// <param name="ExpiresAt">When the link stops working; retries stop then. In the next 30 days.</param>
/// <param name="OrganizationName">The organization's name, shown in the subject and body.</param>
/// <param name="AccountId">The account a reset is for.</param>
/// <param name="InvitationId">The invitation an invite email is for.</param>
/// <param name="InviterName">Who invited, or <see langword="null"/> when unknown.</param>
/// <param name="Role">The invited role: <c>admin</c>, <c>developer</c> or <c>viewer</c>.</param>
/// <param name="Webhook">What a webhook notice names.</param>
public sealed record AccountEmailRequest(
    AccountEmailKind Kind,
    string To,
    string Link,
    DateTimeOffset ExpiresAt,
    string OrganizationName,
    AccountId? AccountId,
    InvitationId? InvitationId,
    string? InviterName,
    string? Role,
    WebhookNotice? Webhook = null)
{
    /// <summary>Leaves out the link.</summary>
    public override string ToString() =>
        $"AccountEmailRequest {{ Kind = {Kind}, To = {To}, ExpiresAt = {ExpiresAt:O}, AccountId = {AccountId}, InvitationId = {InvitationId}, Role = {Role} }}";
}

/// <summary>What the email about a webhook that turned itself off names (spec 0058, AC-14). Never a secret, a body or a query string.</summary>
/// <param name="ProjectName">The project's name.</param>
/// <param name="Url">The webhook's URL with any query replaced by <c>?redacted</c>.</param>
/// <param name="FailingSince">Since when its tries failed with no success.</param>
/// <param name="LastError">The last try's error code, such as <c>http_status</c>, or <see langword="null"/>.</param>
public sealed record WebhookNotice(string ProjectName, string Url, DateTimeOffset FailingSince, string? LastError);

/// <summary>The account emails.</summary>
public enum AccountEmailKind
{
    /// <summary>An invite link (wire name <c>invitation</c>).</summary>
    Invitation,

    /// <summary>A console password reset link (wire name <c>password_reset</c>).</summary>
    PasswordReset,

    /// <summary>A webhook turned itself off (wire name <c>webhook_disabled</c>, spec 0058); its link opens the webhook in the console.</summary>
    WebhookDisabled,
}

/// <summary>Where one account email stands.</summary>
/// <param name="Id">The email.</param>
/// <param name="Status"><c>queued</c>, <c>sent</c> or <c>failed</c>.</param>
/// <param name="Error">The last SMTP error, or why it was not sent.</param>
/// <param name="SentAt">When the server accepted it.</param>
public sealed record AccountEmailStatus(EmailId Id, string Status, string? Error, DateTimeOffset? SentAt);
