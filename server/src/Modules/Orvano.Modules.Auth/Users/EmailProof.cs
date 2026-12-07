using Npgsql;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Users;

/// <summary>
/// The step that proves an existing user's email at a sign in that proved the inbox (spec 0021, AC-9, shared by spec
/// 0022, AC-9): it marks the email verified and, when the user had a password set before that proof, clears it with
/// every email token and every session of the user, all in the caller's transaction under the user's lock.
/// </summary>
internal static class EmailProof
{
    /// <summary>
    /// Proves <paramref name="user"/>'s email with <paramref name="via"/> as the <c>user.email_verified</c> reason. Adds
    /// the ended sessions to <paramref name="ended"/> and answers whether a password was cleared.
    /// </summary>
    public static async Task<bool> ProveAsync(IOutboxWriter outbox, IAuditWriter audit, NpgsqlConnection connection, NpgsqlTransaction transaction,
        OrganizationId organizationId, User user, string via, List<UserSessionId> ended, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(ended);
        var unproven = user.HasUnprovenPassword;
        user.MarkEmailVerified(now);
        if (unproven)
        {
            user.ClearPassword(now);
        }

        await UserSessionRows.UpdateCredentialsAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
        await EmailTokenStore.DeleteAsync(connection, transaction, user.Id, unproven ? null : EmailTokenKinds.Verification, cancellationToken).ConfigureAwait(false);
        await UserChanges.EmailVerifiedAsync(outbox, audit, connection, transaction, organizationId, user, via, now, cancellationToken).ConfigureAwait(false);
        if (!unproven)
        {
            return false;
        }

        ended.AddRange(await UserSessionRows.DeleteAllAsync(connection, transaction, user.Id, cancellationToken).ConfigureAwait(false));
        foreach (var sessionId in ended)
        {
            await UserSessionRows.WriteEndedAsync(outbox, audit, connection, transaction, organizationId, user.ProjectId, sessionId, user.Id,
                EndReasons.PasswordCleared, now, cancellationToken).ConfigureAwait(false);
        }

        await UserChanges.PasswordChangedAsync(outbox, audit, connection, transaction, organizationId, user, UserChanges.ReasonCleared, ended.Count, now, cancellationToken)
            .ConfigureAwait(false);
        return true;
    }
}
