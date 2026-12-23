using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Modules.Auth.Users;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Passwordless;

/// <summary>What one send stores and emails: the kind, the hash to store, and the link or the code to put in the email.</summary>
internal sealed record PasswordlessSend(string Kind, byte[] TokenHash, string? Link, string? Code, bool CreateUser)
{
    /// <summary>Never the link, the code or the hash.</summary>
    public override string ToString() => $"PasswordlessSend {{ Kind = {Kind}, CreateUser = {CreateUser} }}";
}

/// <summary>
/// The send step both <c>auth.send_magic_link</c> and <c>auth.send_passcode</c> end in (spec 0021, "Send"): the gate
/// (spec 0026 moved it first), SMTP, then one transaction that stores the token under the 60 second rule, queues the email and writes the event.
/// The answer is the same <c>202</c> whether or not a user has the email.
/// </summary>
internal sealed partial class PasswordlessSender(
    TenantContextHolder tenant,
    NpgsqlDataSource database,
    IProjectDirectory projects,
    IAuthEmails emails,
    SignInEmailGate gate,
    SignInMethods.SignInGate methods,
    IOutboxWriter outbox,
    IAuditWriter audit,
    IdempotencyClaim idempotency,
    ChangeCommitter committer,
    IDryRunContext dryRun,
    [FromKeyedServices(RejectionLimiter.UserTokens)] RejectionLimiter limiter,
    IOptions<AuthOptions> options,
    AuthMetrics metrics,
    TimeProvider time,
    ILogger<PasswordlessSender> logger)
{
    /// <summary>Sends the link or code to <paramref name="email"/>. The caller validated the email and built the link.</summary>
    public async Task<Results<Accepted, ProblemResult>> SendAsync(HttpContext context, AnonymousProject project, UserEmail email, PasswordlessSend send,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(email);
        ArgumentNullException.ThrowIfNull(send);
        // Spec 0027, AC-13: the switch, from the cache, before the limits count.
        var method = send.Kind == SignInTokenKinds.MagicLink ? SignInMethods.SignInMethodNames.MagicLink : SignInMethods.SignInMethodNames.Passcode;
        if (await methods.CheckMethodAsync(project.ProjectId, method, cancellationToken).ConfigureAwait(false) is { } off)
        {
            return off;
        }

        // Spec 0026: the limits count before the SMTP check, so the answer says nothing more to a caller over them.
        if (await gate.CheckAsync(project.ProjectId, email.Normalized, send.Kind, tenant.ClientIp, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        if (!await emails.IsConfiguredAsync(project.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return EmailLinkFlow.NotConfigured();
        }

        // Whoever asked is unknown: the event row's actor is system, its audit row's anonymous (as spec 0018's recovery).
        tenant.Set(Actor.System, project.OrganizationId, project.ProjectId);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await SigningKeyJobs.UseProjectAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false);
        if (!await projects.HoldAsync(connection, transaction, project.ProjectId, cancellationToken).ConfigureAwait(false))
        {
            return SessionStarter.ProjectGone(project.ProjectId);
        }

        var user = await UserSessionRows.ReadUserByEmailAsync(connection, transaction, email.Normalized, forUpdate: false, cancellationToken).ConfigureAwait(false);
        // Spec 0027: a blocked user (AC-7), and a new email while sign ups are closed (AC-14), get the same answer
        // and nothing is sent or stored.
        if ((user is null && (!send.CreateUser || !await methods.AllowsSignUpAsync(project.ProjectId, cancellationToken).ConfigureAwait(false)))
            || user is { Blocked: true })
        {
            // The same answer as a send, with nothing stored or queued.
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            return TypedResults.Accepted((string?)null);
        }

        var magicLink = send.Kind == SignInTokenKinds.MagicLink;
        var settings = options.Value.Passwordless;
        var expiresAt = now + (magicLink ? settings.MagicLinkLifetime : settings.PasscodeLifetime);
        var issue = await SignInTokenStore.IssueAsync(connection, transaction, project.ProjectId, email.Normalized, send.Kind, email.Value, send.TokenHash,
            send.CreateUser, now, expiresAt, cancellationToken).ConfigureAwait(false);
        if (!issue.Issued)
        {
            // Spec 0021, AC-2: within a minute of the last send, nothing is sent and Retry-After says when to ask again.
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            context.Response.Headers.RetryAfter = EmailLinkFlow.Seconds(issue.CreatedAt + SignInTokenStore.ResendAfter - now);
            return TypedResults.Accepted((string?)null);
        }

        var recipient = user?.Email ?? email.Value;
        var emailId = await emails.QueueAsync(connection, transaction,
            new AuthEmailRequest(project.ProjectId, magicLink ? AuthEmailKind.MagicLink : AuthEmailKind.Passcode, recipient, user?.Id, send.Link, send.Code, expiresAt),
            cancellationToken).ConfigureAwait(false);
        await WriteRequestedAsync(connection, transaction, project, user?.Id, emailId, expiresAt, send, now, cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            if (send.Kind == SignInTokenKinds.MagicLink)
            {
                // Never a passcode: six digits can be guessed.
                limiter.RememberIssued(send.TokenHash);
            }

            metrics.EmailTokenIssued(send.Kind);
            if (user is null)
            {
                LogSentToNewEmail(logger, send.Kind, project.ProjectId);
            }
            else
            {
                LogSent(logger, send.Kind, user.Id, project.ProjectId);
            }
        }

        return TypedResults.Accepted((string?)null);
    }

    // magic_link.requested or passcode.requested, and its audit row: the user when one has the email, else the queued
    // email by its ID, so no audit row holds the address.
    private async Task WriteRequestedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AnonymousProject project, UserId? userId, EmailId emailId,
        DateTimeOffset expiresAt, PasswordlessSend send, DateTimeOffset now, CancellationToken cancellationToken)
    {
        string type;
        if (send.Kind == SignInTokenKinds.MagicLink)
        {
            type = MagicLinkRequested.Type;
            await outbox.WriteAsync(connection, transaction, MagicLinkRequested.Definition, project.OrganizationId, project.ProjectId, null,
                new MagicLinkRequested(project.ProjectId, userId, emailId, expiresAt, send.CreateUser), now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            type = PasscodeRequested.Type;
            await outbox.WriteAsync(connection, transaction, PasscodeRequested.Definition, project.OrganizationId, project.ProjectId, null,
                new PasscodeRequested(project.ProjectId, userId, emailId, expiresAt, send.CreateUser), now, cancellationToken).ConfigureAwait(false);
        }

        var (targetType, targetId) = userId is { } id ? ("user", id.ToString()) : ("email", emailId.ToString());
        await audit.WriteAsync(connection, transaction, new AuditEntry(type, targetType, targetId,
            AuditDiff.Of(null, [("expires_at", expiresAt), ("new_email", userId is null)]), project.OrganizationId, project.ProjectId, now, Anonymous: true),
            cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Sent a {Kind} sign in email to the user {UserId} in the project {ProjectId}")]
    private static partial void LogSent(ILogger logger, string kind, UserId userId, ProjectId projectId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sent a {Kind} sign in email to a new email in the project {ProjectId}")]
    private static partial void LogSentToNewEmail(ILogger logger, string kind, ProjectId projectId);
}
