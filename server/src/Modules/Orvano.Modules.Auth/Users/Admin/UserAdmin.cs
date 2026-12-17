using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Api.Paging;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Modules.Auth.Domain;
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Modules.Auth.OAuth;
using Orvano.Modules.Auth.Passwordless;
using Orvano.Modules.Auth.Passwords;
using Orvano.Modules.Auth.PasswordSignIn;
using Orvano.Modules.Auth.Security;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Paging;

namespace Orvano.Modules.Auth.Users.Admin;

/// <summary>The filters of a users list (spec 0027, AC-1), already checked.</summary>
/// <param name="UserId">The one user a search for a user ID matches, or <see langword="null"/>.</param>
/// <param name="EmailPart">The normalized text the email must contain, or <see langword="null"/>.</param>
/// <param name="Label">The label the user must hold, or <see langword="null"/>.</param>
/// <param name="Blocked">Blocked users only, active users only, or both when <see langword="null"/>.</param>
internal sealed record UserListFilter(UserId? UserId, string? EmailPart, string? Label, bool? Blocked)
{
    /// <summary>The longest <c>search</c> after trimming.</summary>
    public const int MaxSearchLength = 254;

    /// <summary>Reads and checks the query filters, or the <c>400</c> naming each bad one.</summary>
    public static bool TryRead(string? search, string? label, string? blocked, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out UserListFilter? filter,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out ProblemResult? problem)
    {
        var errors = new List<FieldError>();
        UserId? userId = null;
        string? emailPart = null;
        var text = search?.Trim() ?? "";
        if (text.Length > MaxSearchLength)
        {
            errors.Add(new FieldError("query", "search", "too_long", $"search is at most {MaxSearchLength} characters."));
        }
        else if (text.Length > 0)
        {
            if (Wire.Ids.UserId.TryParse(text, null, out var id))
            {
                userId = id;
            }
            else
            {
                emailPart = AccountEmail.Normalize(text);
            }
        }

        if (label is not null && !UserLabels.IsValid(label))
        {
            errors.Add(new FieldError("query", "label", "invalid_label", "label is one label: 1 to 36 lowercase letters, digits, '_' and '-', starting with a letter or digit."));
        }

        bool? onlyBlocked = blocked switch
        {
            null => null,
            "true" => true,
            "false" => false,
            _ => null,
        };
        if (blocked is not null and not "true" and not "false")
        {
            errors.Add(new FieldError("query", "blocked", "invalid", "blocked is true or false."));
        }

        filter = errors.Count > 0 ? null : new UserListFilter(userId, emailPart, label, onlyBlocked);
        problem = errors.Count > 0 ? PlatformErrors.ValidationFailed.Problem([.. errors]) : null;
        return filter is not null;
    }
}

/// <summary>
/// The user management handlers of spec 0027, shared by the <c>server</c> endpoints under <c>/v1/users</c> (a key with
/// <c>auth.read</c> or <c>auth.write</c>) and the <c>management</c> twins under <c>/v1/auth/users</c> (a console
/// member). Each acts in the caller's project under its wall; every change writes its event and audit row with the
/// caller as actor, in one transaction, with one time.
/// </summary>
internal sealed partial class UserAdmin(
    NpgsqlDataSource database,
    IProjectDirectory projects,
    PasswordPolicy policy,
    SecuritySettingsCache security,
    PasswordHashGate hashes,
    IOutboxWriter outbox,
    IAuditWriter audit,
    ChangeCommitter committer,
    IdempotencyClaim idempotency,
    IDryRunContext dryRun,
    IOptions<AuthOptions> options,
    AuthMetrics metrics,
    TimeProvider time,
    ILogger<UserAdmin> logger)
{
    /// <summary>AC-1: a page of the project's users, newest first, each with its identities.</summary>
    public async Task<Page<UserBody>> ListAsync(ProjectId projectId, UserListFilter filter, PageRequest page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(page);
        var before = ReadCursor(page);
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var users = await UserQueries.ListAsync(connection, transaction, filter, before, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        await UserIdentityStore.LoadManyAsync(connection, transaction, users, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return page.ToPage([.. users.Select(UserBody.From)], u => [u.CreatedAt, u.Id.ToString()]);
    }

    /// <summary>AC-2: one user with its identities, or <c>user.not_found</c>.</summary>
    public async Task<Results<Ok<UserBody>, ProblemResult>> GetAsync(ProjectId projectId, UserId userId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var user = await UserSessionRows.ReadUserAsync(connection, transaction, userId, forUpdate: false, cancellationToken).ConfigureAwait(false);
        if (user is not null)
        {
            await UserIdentityStore.LoadAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return user is null ? SessionStarter.UserNotFound(userId) : TypedResults.Ok(UserBody.From(user));
    }

    /// <summary>
    /// AC-3 to AC-7: changes any subset of the email, the verified state, the password, the labels and the block. Checks
    /// run in the spec's order: the body's shape, the user, the password rules, the cross field rules, then the email's
    /// uniqueness. A body that changes nothing writes nothing. With <paramref name="mayAddLabels"/> false (an agent
    /// without <c>admin</c>, spec 0097, SR-25) the new labels must be a subset of the locked row's.
    /// </summary>
    public async Task<Results<Ok<UserBody>, ProblemResult>> UpdateAsync(ProjectId projectId, OrganizationId organizationId, UserId userId,
        UpdateUserRequest request, CancellationToken cancellationToken, bool mayAddLabels = true)
    {
        ArgumentNullException.ThrowIfNull(request);

        // The body's shape.
        var errors = new List<FieldError>();
        if (request.EmailVerified is { HasValue: true, Value: null })
        {
            errors.Add(new FieldError("body", "email_verified", "invalid_type", "email_verified is true or false."));
        }

        if (request.Blocked is { HasValue: true, Value: null })
        {
            errors.Add(new FieldError("body", "blocked", "invalid_type", "blocked is true or false."));
        }

        UserEmail? newEmail = null;
        if (request.Email is { HasValue: true, Value: { } emailText } && !UserEmail.TryCreate(emailText, out newEmail, out var reason))
        {
            errors.Add(new FieldError("body", "email", "invalid_format", reason));
        }

        IReadOnlyList<string>? newLabels = null;
        if (request.Labels.HasValue && !UserLabels.TryNormalize(request.Labels.Value, "labels", out newLabels, out var labelError))
        {
            errors.Add(labelError);
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        // A new password: the rules and the hash run before any lock (spec 0018's change password does the same).
        string? hash = null;
        string? checkedEmailNormalized = null;
        var settingPassword = request.Password is { HasValue: true, Value: not null };
        if (request.Password is { HasValue: true, Value: { } password })
        {
            var unlocked = await ReadUnlockedAsync(projectId, userId, cancellationToken).ConfigureAwait(false);
            if (unlocked is null)
            {
                return SessionStarter.UserNotFound(userId);
            }

            var emailAfter = request.Email.HasValue ? newEmail?.Value : unlocked.Email;
            var rules = await security.GetAsync(projectId, cancellationToken).ConfigureAwait(false);
            if (await policy.CheckAsync(password, emailAfter, rules.PasswordMinLength, rules.BreachedPasswordCheck, cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                return PasswordFlow.Refused("password", refusal);
            }

            if (emailAfter is null)
            {
                return EmailRequired("password", "A password needs an email to sign in with. Give the user an email in the same request.");
            }

            try
            {
                hash = await hashes.HashAsync(password, cancellationToken).ConfigureAwait(false);
            }
            catch (AuthBusyException)
            {
                return SessionEndpoints.Busy();
            }

            checkedEmailNormalized = unlocked.EmailNormalized;
        }

        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(projectId);
        }

        var user = await UserSessionRows.ReadUserAsync(connection, transaction, userId, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return SessionStarter.UserNotFound(userId);
        }

        if (!mayAddLabels && newLabels is not null && newLabels.Except(user.Labels, StringComparer.Ordinal).Any())
        {
            return UserLabels.AgentMayNotAdd();
        }

        if (settingPassword && !string.Equals(user.EmailNormalized, checkedEmailNormalized, StringComparison.Ordinal))
        {
            // The password was checked against an email that changed since: let the caller try again.
            return SessionEndpoints.Busy();
        }

        // The cross field rules, against the locked row.
        var emailAfterChange = request.Email.HasValue ? newEmail : (user.Email is null ? null : new UserEmail(user.Email, user.EmailNormalized!));
        var passwordAfter = request.Password.HasValue ? request.Password.Value is not null : user.PasswordHash is not null;
        if (request.Email is { HasValue: true, Value: null } && passwordAfter)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "email", "password_needs_email",
                "The user has a password, which needs an email. Remove the password in the same request (password: null) first."));
        }

        if (request.EmailVerified.HasValue && emailAfterChange is null)
        {
            return EmailRequired("email_verified", "The user has no email to mark verified or not.");
        }

        // Apply, against a snapshot of the row.
        var before = Snapshot.Of(user);
        if (request.Email.HasValue)
        {
            user.ChangeEmail(newEmail, now);
        }

        if (request.EmailVerified.HasValue)
        {
            user.SetEmailVerified(request.EmailVerified.Value == true, now);
        }

        if (request.Password.HasValue)
        {
            if (hash is not null)
            {
                user.SetPassword(hash, now);
            }
            else if (user.PasswordHash is not null)
            {
                user.ClearPassword(now);
            }
        }

        if (newLabels is not null)
        {
            user.ReplaceLabels(newLabels, now);
        }

        if (request.Blocked.HasValue)
        {
            user.SetBlocked(request.Blocked.Value == true, now);
        }

        var after = Snapshot.Of(user);
        var changed = before.Changes(after, passwordSet: hash is not null);
        if (changed.Count == 0)
        {
            await UserIdentityStore.LoadAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(UserBody.From(user));
        }

        try
        {
            await UserSessionRows.UpdateUserAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation && exception.ConstraintName == Persistence.AuthDbContext.UserEmailIndex)
        {
            return AuthErrors.UserEmailTaken.Problem("Another user of this project already has this email.");
        }

        // AC-5: a new address ends every pending link and code of both addresses, and both failure counts.
        var addressMoved = !string.Equals(before.EmailNormalized, after.EmailNormalized, StringComparison.Ordinal);
        if (addressMoved || (before.HasPassword && !after.HasPassword))
        {
            await EmailTokenStore.DeleteAsync(connection, transaction, user.Id, null, cancellationToken).ConfigureAwait(false);
        }

        if (addressMoved)
        {
            foreach (var address in new[] { before.EmailNormalized, after.EmailNormalized }.OfType<string>())
            {
                await SignInTokenStore.DeleteEmailAsync(connection, transaction, projectId, address, cancellationToken).ConfigureAwait(false);
                await UserSignInThrottle.DeleteInAsync(connection, transaction, projectId, UserSignInThrottle.KeyFor(address), cancellationToken).ConfigureAwait(false);
            }
        }

        // AC-6 and AC-7: a block or a new or removed password ends every session.
        var endReason = !before.Blocked && after.Blocked ? EndReasons.Blocked
            : hash is not null ? EndReasons.PasswordSet
            : before.HasPassword && !after.HasPassword ? EndReasons.PasswordCleared
            : null;
        List<UserSessionId> ended = [];
        if (endReason is not null)
        {
            ended = await UserSessionRows.DeleteAllAsync(connection, transaction, user.Id, cancellationToken).ConfigureAwait(false);
            foreach (var sessionId in ended)
            {
                await UserSessionRows.WriteEndedAsync(outbox, audit, connection, transaction, organizationId, projectId, sessionId, user.Id, endReason, now, cancellationToken).ConfigureAwait(false);
            }
        }

        await outbox.WriteAsync(connection, transaction, UserUpdated.Definition, organizationId, projectId, null,
            new UserUpdated(user.Id, projectId, changed, [.. user.Labels], user.Blocked), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(UserUpdated.Type, "user", user.Id.ToString(),
            before.Diff(after, changed), organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await UserIdentityStore.LoadAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);

        if (!dryRun.Active)
        {
            foreach (var change in changed)
            {
                metrics.UserChanged(change switch
                {
                    "blocked" => after.Blocked ? UserChangeNames.Blocked : UserChangeNames.Unblocked,
                    _ => change,
                });
            }

            if (endReason is not null)
            {
                metrics.UserSessionsEnded(endReason, ended.Count);
                foreach (var sessionId in ended)
                {
                    SessionStarter.LogEnded(logger, sessionId, user.Id, endReason);
                }
            }

            var names = string.Join(",", changed);
            LogUpdated(logger, user.Id, projectId, names);
        }

        return TypedResults.Ok(UserBody.From(user));
    }

    /// <summary>
    /// AC-8: deletes the user with everything Auth holds about them, in one transaction. Their sessions, email tokens
    /// and identities cascade; the sign in tokens and failure count of their email are keyed by the email and go here.
    /// </summary>
    public async Task<Results<NoContent, ProblemResult>> DeleteAsync(ProjectId projectId, OrganizationId organizationId, UserId userId, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(projectId);
        }

        var user = await UserSessionRows.ReadUserAsync(connection, transaction, userId, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return SessionStarter.UserNotFound(userId);
        }

        var sessions = await UserSessionRows.LockUserSessionsAsync(connection, transaction, user.Id, cancellationToken).ConfigureAwait(false);
        if (user.EmailNormalized is { } address)
        {
            await SignInTokenStore.DeleteEmailAsync(connection, transaction, projectId, address, cancellationToken).ConfigureAwait(false);
            await UserSignInThrottle.DeleteInAsync(connection, transaction, projectId, UserSignInThrottle.KeyFor(address), cancellationToken).ConfigureAwait(false);
        }

        await using (var delete = new NpgsqlCommand("DELETE FROM auth.users WHERE id = $1", connection, transaction))
        {
            delete.Parameters.Add(UserSessionRows.Uuid(user.Id.Value));
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await outbox.WriteAsync(connection, transaction, UserDeleted.Definition, organizationId, projectId, null,
            new UserDeleted(user.Id, projectId, user.Email, sessions.Count), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(UserDeleted.Type, "user", user.Id.ToString(),
            AuditDiff.Of([("sessions_ended", sessions.Count)], null), organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            metrics.UserChanged(UserChangeNames.Deleted);
            LogDeleted(logger, user.Id, projectId, sessions.Count);
        }

        return ApiResults.NoContent();
    }

    /// <summary>AC-9: a page of the user's live sessions, newest first.</summary>
    public async Task<Results<Ok<Page<UserSessionBody>>, ProblemResult>> ListSessionsAsync(ProjectId projectId, UserId userId, PageRequest page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        var before = ReadSessionCursor(page);
        var settings = options.Value.UserSessions;
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (await UserSessionRows.ReadUserAsync(connection, transaction, userId, forUpdate: false, cancellationToken).ConfigureAwait(false) is null)
        {
            return SessionStarter.UserNotFound(userId);
        }

        var sessions = await UserQueries.ListLiveSessionsAsync(connection, transaction, userId, now, settings.IdleTimeout, before, page.Limit + 1, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(page.ToPage([.. sessions.Select(s => UserSessionBody.From(s, settings.IdleTimeout))], s => [s.CreatedAt, s.Id.ToString()]));
    }

    /// <summary>AC-9: ends one live session of the user (reason <c>ended_by_server</c>).</summary>
    public async Task<Results<NoContent, ProblemResult>> EndSessionAsync(ProjectId projectId, OrganizationId organizationId, UserId userId, UserSessionId sessionId,
        CancellationToken cancellationToken)
    {
        var settings = options.Value.UserSessions;
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        if (await UserSessionRows.ReadUserAsync(connection, transaction, userId, forUpdate: true, cancellationToken).ConfigureAwait(false) is null)
        {
            return SessionStarter.UserNotFound(userId);
        }

        var session = await UserSessionRows.ReadSessionAsync(connection, transaction, sessionId, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (session is null || session.UserId != userId || UserSession.IsExpired(session.LastRefreshedAt, session.ExpiresAt, now, settings.IdleTimeout))
        {
            return AuthErrors.UserSessionNotFound.Problem($"The user {userId} has no live session with the ID {sessionId}.");
        }

        await UserSessionRows.DeleteAsync(connection, transaction, session.Id, cancellationToken).ConfigureAwait(false);
        await UserSessionRows.WriteEndedAsync(outbox, audit, connection, transaction, organizationId, projectId, session.Id, userId, EndReasons.EndedByServer, now, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            metrics.UserSessionsEnded(EndReasons.EndedByServer, 1);
            metrics.UserChanged(UserChangeNames.SessionsEnded);
            SessionStarter.LogEnded(logger, session.Id, userId, EndReasons.EndedByServer);
        }

        return ApiResults.NoContent();
    }

    /// <summary>AC-10: removes one Google or Apple identity, never a no email user's last one.</summary>
    public async Task<Results<NoContent, ProblemResult>> DeleteIdentityAsync(ProjectId projectId, OrganizationId organizationId, UserId userId, UserIdentityId identityId,
        CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var user = await UserSessionRows.ReadUserAsync(connection, transaction, userId, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return SessionStarter.UserNotFound(userId);
        }

        await UserIdentityStore.LoadAsync(connection, transaction, user, cancellationToken).ConfigureAwait(false);
        if (user.Identities.FirstOrDefault(i => i.Id == identityId) is not { } identity)
        {
            return AuthErrors.UserIdentityNotFound.Problem($"The user {userId} has no Google or Apple account with the ID {identityId}.");
        }

        if (user.Email is null && user.Identities.Count == 1)
        {
            return AuthErrors.UserLastSignInMethod.Problem("This is the user's only way to sign in: they have no email and no other Google or Apple account.");
        }

        await UserIdentityStore.DeleteAsync(connection, transaction, userId, identityId, cancellationToken).ConfigureAwait(false);
        await outbox.WriteAsync(connection, transaction, UserIdentityRemoved.Definition, organizationId, projectId, null,
            new UserIdentityRemoved(userId, projectId, identityId, identity.Provider), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(UserIdentityRemoved.Type, "user", userId.ToString(),
            AuditDiff.Of([("identity_id", identityId.ToString()), ("provider", identity.Provider)], null), organizationId, projectId, now), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            metrics.UserChanged(UserChangeNames.IdentityRemoved);
            LogIdentityRemoved(logger, identityId, userId, projectId);
        }

        return ApiResults.NoContent();
    }

    private async Task<User?> ReadUnlockedAsync(ProjectId projectId, UserId userId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, projectId, cancellationToken).ConfigureAwait(false);
        var user = await UserSessionRows.ReadUserAsync(connection, transaction, userId, forUpdate: false, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return user;
    }

    private static ProblemResult EmailRequired(string field, string detail) =>
        PlatformErrors.ValidationFailed.Problem(new FieldError("body", field, "email_required", detail));

    private static (DateTimeOffset CreatedAt, Guid Id)? ReadCursor(PageRequest page)
    {
        if (page.AfterKeys(2) is not { } keys)
        {
            return null;
        }

        return TryTime(keys[0], out var at) && keys[1].ValueKind == JsonValueKind.String && UserId.TryParse(keys[1].GetString(), null, out var id)
            ? (at, id.Value)
            : throw PageRequest.InvalidCursor();
    }

    private static (DateTimeOffset CreatedAt, Guid Id)? ReadSessionCursor(PageRequest page)
    {
        if (page.AfterKeys(2) is not { } keys)
        {
            return null;
        }

        return TryTime(keys[0], out var at) && keys[1].ValueKind == JsonValueKind.String && UserSessionId.TryParse(keys[1].GetString(), null, out var id)
            ? (at, id.Value)
            : throw PageRequest.InvalidCursor();
    }

    private static bool TryTime(JsonElement key, out DateTimeOffset at)
    {
        at = default;
        return key.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(key.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out at);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Changed the user {UserId} in the project {ProjectId} ({Changed})")]
    private static partial void LogUpdated(ILogger logger, UserId userId, ProjectId projectId, string changed);

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted the user {UserId} in the project {ProjectId}, ending {Sessions} sessions")]
    private static partial void LogDeleted(ILogger logger, UserId userId, ProjectId projectId, int sessions);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed the identity {IdentityId} of the user {UserId} in the project {ProjectId}")]
    private static partial void LogIdentityRemoved(ILogger logger, UserIdentityId identityId, UserId userId, ProjectId projectId);

    /// <summary>What an update compares: the fields <c>user.updated</c> may name.</summary>
    private sealed record Snapshot(string? EmailNormalized, string? Email, bool EmailVerified, bool HasPassword, string? PasswordHash, IReadOnlyList<string> Labels, bool Blocked)
    {
        public static Snapshot Of(User user) => new(user.EmailNormalized, user.Email, user.EmailVerifiedAt is not null, user.PasswordHash is not null,
            user.PasswordHash, [.. user.Labels], user.Blocked);

        /// <summary>The changed field names, sorted.</summary>
        public List<string> Changes(Snapshot after, bool passwordSet)
        {
            var changed = new List<string>();
            if (Blocked != after.Blocked)
            {
                changed.Add("blocked");
            }

            if (!string.Equals(Email, after.Email, StringComparison.Ordinal))
            {
                changed.Add("email");
            }

            if (EmailVerified != after.EmailVerified)
            {
                changed.Add("email_verified");
            }

            if (!Labels.SequenceEqual(after.Labels, StringComparer.Ordinal))
            {
                changed.Add("labels");
            }

            if (passwordSet || HasPassword != after.HasPassword)
            {
                changed.Add("password");
            }

            return changed;
        }

        /// <summary>The audit diff: never an email or a password.</summary>
        public JsonElement Diff(Snapshot after, IReadOnlyList<string> changed)
        {
            var before = new List<(string, object?)>();
            var now = new List<(string, object?)>();
            if (changed.Contains("blocked"))
            {
                before.Add(("blocked", Blocked));
                now.Add(("blocked", after.Blocked));
            }

            if (changed.Contains("email"))
            {
                now.Add(("email_changed", true));
            }

            if (changed.Contains("email_verified"))
            {
                before.Add(("email_verified", EmailVerified));
                now.Add(("email_verified", after.EmailVerified));
            }

            if (changed.Contains("labels"))
            {
                before.Add(("labels", Labels));
                now.Add(("labels", after.Labels));
            }

            if (changed.Contains("password"))
            {
                now.Add(("password", after.HasPassword ? "set" : "cleared"));
            }

            return AuditDiff.Of(before.Count == 0 ? null : before, now);
        }
    }
}

/// <summary>The <c>change</c> tag of <c>orvano.auth.user_changes</c> (spec 0027, "Observability").</summary>
internal static class UserChangeNames
{
    public const string Blocked = "blocked";
    public const string Unblocked = "unblocked";
    public const string Deleted = "deleted";
    public const string IdentityRemoved = "identity_removed";
    public const string SessionsEnded = "sessions_ended";
}

/// <summary>The raw reads behind the users and sessions lists (spec 0027), under the caller's wall.</summary>
internal static class UserQueries
{
    /// <summary>AC-1: the users matching the filter, newest first, after the cursor; <paramref name="take"/> at most.</summary>
    public static async Task<List<User>> ListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserListFilter filter,
        (DateTimeOffset CreatedAt, Guid Id)? before, int take, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var where = new List<string>();
        await using var command = new NpgsqlCommand { Connection = connection, Transaction = transaction };
        string Next(NpgsqlParameter parameter)
        {
            command.Parameters.Add(parameter);
            return "$" + command.Parameters.Count.ToString(CultureInfo.InvariantCulture);
        }

        if (filter.UserId is { } id)
        {
            where.Add($"id = {Next(UserSessionRows.Uuid(id.Value))}");
        }

        if (filter.EmailPart is { } part)
        {
            var escaped = part.Replace(@"\", @"\\", StringComparison.Ordinal).Replace("%", @"\%", StringComparison.Ordinal).Replace("_", @"\_", StringComparison.Ordinal);
            where.Add($"email_normalized LIKE '%' || {Next(new NpgsqlParameter { Value = escaped, NpgsqlDbType = NpgsqlDbType.Text })} || '%' ESCAPE '\\'");
        }

        if (filter.Label is { } label)
        {
            where.Add($"labels @> ARRAY[{Next(new NpgsqlParameter { Value = label, NpgsqlDbType = NpgsqlDbType.Text })}]::text[]");
        }

        if (filter.Blocked is { } blocked)
        {
            where.Add(blocked ? "blocked_at IS NOT NULL" : "blocked_at IS NULL");
        }

        if (before is { } cursor)
        {
            var at = Next(UserSessionRows.Time(cursor.CreatedAt));
            var after = Next(UserSessionRows.Uuid(cursor.Id));
            where.Add($"(created_at, id) < ({at}, {after})");
        }

        var limit = Next(new NpgsqlParameter { Value = take, NpgsqlDbType = NpgsqlDbType.Integer });
        command.CommandText = $"SELECT {UserSessionRows.UserColumns} FROM auth.users"
            + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
            + $" ORDER BY created_at DESC, id DESC LIMIT {limit}";
        var users = new List<User>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            users.Add(UserSessionRows.ReadUser(reader));
        }

        return users;
    }

    /// <summary>AC-9: the user's sessions that are neither past their limit nor idle expired, newest first, after the cursor.</summary>
    public static async Task<List<UserSession>> ListLiveSessionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, UserId userId, DateTimeOffset now,
        TimeSpan idleTimeout, (DateTimeOffset CreatedAt, Guid Id)? before, int take, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT {UserSessionRows.SessionColumns} FROM auth.user_sessions
            WHERE user_id = $1 AND expires_at > $2 AND last_refreshed_at > $3
            {(before is null ? "" : "AND (created_at, id) < ($5, $6)")}
            ORDER BY created_at DESC, id DESC LIMIT $4
            """, connection, transaction);
        command.Parameters.Add(UserSessionRows.Uuid(userId.Value));
        command.Parameters.Add(UserSessionRows.Time(now));
        command.Parameters.Add(UserSessionRows.Time(now - idleTimeout));
        command.Parameters.Add(new NpgsqlParameter { Value = take, NpgsqlDbType = NpgsqlDbType.Integer });
        if (before is { } cursor)
        {
            command.Parameters.Add(UserSessionRows.Time(cursor.CreatedAt));
            command.Parameters.Add(UserSessionRows.Uuid(cursor.Id));
        }

        var sessions = new List<UserSession>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            sessions.Add(UserSessionRows.ReadSession(reader));
        }

        return sessions;
    }
}
