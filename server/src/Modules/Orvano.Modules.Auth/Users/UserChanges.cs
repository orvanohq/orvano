using Npgsql;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Users;

/// <summary>
/// The spec 0018 user events, each with its audit row of the same action and time in the caller's transaction. No
/// audit row holds the email, a password, a hash, a token or a link.
/// </summary>
internal static class UserChanges
{
    /// <summary>The <c>via</c> of <c>user.email_verified</c>.</summary>
    public const string ViaLink = "link";

    /// <inheritdoc cref="ViaLink"/>
    public const string ViaPasswordReset = "password_reset";

    /// <inheritdoc cref="ViaLink"/>
    public const string ViaMagicLink = "magic_link";

    /// <inheritdoc cref="ViaLink"/>
    public const string ViaPasscode = "passcode";

    /// <summary>Spec 0022: a Google sign in whose provider verified the email. Also the session method.</summary>
    public const string ViaGoogle = "google";

    /// <summary>Spec 0022: an Apple sign in. Also the session method.</summary>
    public const string ViaApple = "apple";

    /// <summary>The <c>reason</c> of <c>user.password_changed</c>.</summary>
    public const string ReasonReset = "reset";

    /// <inheritdoc cref="ReasonReset"/>
    public const string ReasonChange = "change";

    /// <summary>Spec 0021: a passwordless sign in removed a password set before the email was proven.</summary>
    public const string ReasonCleared = "cleared";

    public static async Task PasswordChangedAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction transaction,
        OrganizationId organizationId, User user, string reason, int sessionsEnded, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(user);
        await outbox.WriteAsync(connection, transaction, UserPasswordChanged.Definition, organizationId, user.ProjectId, null,
            new UserPasswordChanged(user.Id, user.ProjectId, reason, sessionsEnded), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(UserPasswordChanged.Type, "user", user.Id.ToString(),
            AuditDiff.Of(null, [("reason", reason), ("sessions_ended", sessionsEnded)]), organizationId, user.ProjectId, now), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes <c>user.identity_linked</c> (spec 0022) and its audit row, which records only the provider and whether the
    /// user is new: never the provider's subject or email.
    /// </summary>
    public static async Task IdentityLinkedAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction transaction,
        OrganizationId organizationId, UserIdentity identity, bool newUser, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(identity);
        await outbox.WriteAsync(connection, transaction, UserIdentityLinked.Definition, organizationId, identity.ProjectId, null,
            new UserIdentityLinked(identity.ProjectId, identity.UserId, identity.Id, identity.Provider, newUser), identity.CreatedAt, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(UserIdentityLinked.Type, "user", identity.UserId.ToString(),
            AuditDiff.Of(null, [("provider", identity.Provider), ("new_user", newUser)]), organizationId, identity.ProjectId, identity.CreatedAt), cancellationToken).ConfigureAwait(false);
    }

    public static async Task EmailVerifiedAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction transaction,
        OrganizationId organizationId, User user, string via, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(user);
        await outbox.WriteAsync(connection, transaction, UserEmailVerified.Definition, organizationId, user.ProjectId, null,
            new UserEmailVerified(user.Id, user.ProjectId, via), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(UserEmailVerified.Type, "user", user.Id.ToString(),
            AuditDiff.Of([("email_verified", false)], [("email_verified", true), ("via", via)]), organizationId, user.ProjectId, now), cancellationToken).ConfigureAwait(false);
    }

    public static async Task VerificationRequestedAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction transaction,
        OrganizationId organizationId, User user, EmailId emailId, DateTimeOffset expiresAt, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(user);
        await outbox.WriteAsync(connection, transaction, UserVerificationRequested.Definition, organizationId, user.ProjectId, null,
            new UserVerificationRequested(user.Id, user.ProjectId, emailId, expiresAt), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(UserVerificationRequested.Type, "user", user.Id.ToString(),
            AuditDiff.Of(null, [("expires_at", expiresAt)]), organizationId, user.ProjectId, now), cancellationToken).ConfigureAwait(false);
    }

    public static async Task PasswordResetRequestedAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction transaction,
        OrganizationId organizationId, User user, EmailId emailId, DateTimeOffset expiresAt, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(audit);
        ArgumentNullException.ThrowIfNull(user);
        await outbox.WriteAsync(connection, transaction, UserPasswordResetRequested.Definition, organizationId, user.ProjectId, null,
            new UserPasswordResetRequested(user.Id, user.ProjectId, emailId, expiresAt), now, cancellationToken).ConfigureAwait(false);
        // Spec 0018: whoever asked is unknown, so the audit row's actor is anonymous (the event row says system).
        await audit.WriteAsync(connection, transaction, new AuditEntry(UserPasswordResetRequested.Type, "user", user.Id.ToString(),
            AuditDiff.Of(null, [("expires_at", expiresAt)]), organizationId, user.ProjectId, now, Anonymous: true), cancellationToken).ConfigureAwait(false);
    }
}
