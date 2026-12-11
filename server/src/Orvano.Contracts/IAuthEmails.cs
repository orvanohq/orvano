using System.Data.Common;
using Orvano.Wire.Ids;

namespace Orvano.Contracts;

/// <summary>
/// Sends the four built in auth emails (spec 0017). Implemented by the Email module; sign in methods (features 20 and
/// 23) call it inside their own transaction and never touch SMTP, templates or retries.
/// </summary>
public interface IAuthEmails
{
    /// <summary>
    /// Queues one auth email in the caller's open transaction and returns its ID. It is sent only if the transaction
    /// commits, at least once, with retries until <see cref="AuthEmailRequest.ExpiresAt"/>. The link or code is sealed
    /// with the project's data key before it is stored.
    /// </summary>
    /// <param name="connection">The caller's open Npgsql connection.</param>
    /// <param name="transaction">The caller's open Npgsql transaction on that connection.</param>
    /// <param name="request">The email to send.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <exception cref="ArgumentException">The request breaks a rule of spec 0017, AC-12. Nothing is queued.</exception>
    Task<EmailId> QueueAsync(DbConnection connection, DbTransaction transaction, AuthEmailRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the project's email can go: the project has its own SMTP settings or the instance has some (spec 0054,
    /// AC-22), so a caller can refuse early instead of queuing an email that cannot go.
    /// </summary>
    /// <param name="project">The project the email is for.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<bool> IsConfiguredAsync(ProjectId project, CancellationToken cancellationToken);
}

/// <summary>
/// One auth email. <see cref="Link"/> and <see cref="Code"/> are secrets: never log them. <see cref="ToString"/> leaves
/// them out.
/// </summary>
/// <param name="ProjectId">The project the email is for. Its name is the sender name and <c>{{app_name}}</c>.</param>
/// <param name="Kind">Which of the four emails.</param>
/// <param name="To">The recipient, by spec 0010's email rule.</param>
/// <param name="UserId">The end user, when the caller knows one.</param>
/// <param name="Link">The absolute <c>http</c> or <c>https</c> link, for every kind but <see cref="AuthEmailKind.Passcode"/>.</param>
/// <param name="Code">The code, 4 to 12 of <c>A</c> to <c>Z</c> and <c>0</c> to <c>9</c>, for <see cref="AuthEmailKind.Passcode"/> only.</param>
/// <param name="ExpiresAt">When the link or code stops working: in the next 7 days. Retries stop then.</param>
public sealed record AuthEmailRequest(ProjectId ProjectId, AuthEmailKind Kind, string To, UserId? UserId, string? Link, string? Code, DateTimeOffset ExpiresAt)
{
    /// <summary>The request without its link or code.</summary>
    public override string ToString() =>
        $"AuthEmailRequest {{ ProjectId = {ProjectId}, Kind = {Kind}, To = {To}, UserId = {UserId}, ExpiresAt = {ExpiresAt:O} }}";
}

/// <summary>The four built in auth emails.</summary>
public enum AuthEmailKind
{
    /// <summary>Confirms an email address after sign up (<c>verification</c>).</summary>
    Verification,

    /// <summary>Signs a user in with one click (<c>magic_link</c>).</summary>
    MagicLink,

    /// <summary>Carries a one time code to type in (<c>passcode</c>).</summary>
    Passcode,

    /// <summary>Lets a user choose a new password (<c>password_reset</c>).</summary>
    PasswordReset,
}
