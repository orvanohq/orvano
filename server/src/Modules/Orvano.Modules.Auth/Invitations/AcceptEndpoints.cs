using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Auth.Domain;
using Orvano.Modules.Auth.Passwords;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.Setup;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Invitations;

/// <summary>The organization an invite link joins.</summary>
/// <param name="Name">Its name.</param>
internal sealed record InvitationOrganization(string Name);

/// <summary>What an invite link offers, for the invite page.</summary>
/// <param name="Email">The invited email: the new account's email.</param>
/// <param name="Role">The role it grants: <c>admin</c>, <c>developer</c> or <c>viewer</c>.</param>
/// <param name="Organization">The organization it joins.</param>
/// <param name="InvitedByName">The inviting admin's name, or <see langword="null"/> once their account is gone.</param>
/// <param name="ExpiresAt">When the link stops working.</param>
internal sealed record InvitationPreview(string Email, string Role, InvitationOrganization Organization, string? InvitedByName, DateTimeOffset ExpiresAt);

/// <summary>Joining with an invite link: the token from the link, the person's name and their new password.</summary>
internal sealed class AcceptInvitationRequest
{
    /// <summary>The token from the invite link (the part after <c>#</c>).</summary>
    [Required]
    public required SecretValue Token { get; init; }

    /// <summary>Your name: 1 to 100 characters.</summary>
    [Required]
    public required string Name { get; init; }

    /// <summary>Your password: 12 to 256 characters, not the email.</summary>
    [Required]
    public required SecretValue Password { get; init; }
}

/// <summary>
/// The anonymous invite link endpoints (spec 0011, "Preview", "Accept"): <c>GET /v1/invitation</c> and
/// <c>POST /v1/invitation/accept</c>. The token rides in a header or the body, never the query string.
/// </summary>
internal static partial class AcceptEndpoints
{
    private const string FindByHash = """
        SELECT i.email, i.email_normalized, i.role, a.name, i.expires_at
        FROM auth.invitations i LEFT JOIN auth.accounts a ON a.id = i.invited_by
        WHERE i.token_hash = $1
        """;

    public static void Map(RouteGroupBuilder invitation)
    {
        invitation.MapGet("", PreviewAsync)
            .AllowAnonymous()
            .WithName("invitation.preview")
            .WithSummary("See what an invite link offers: the email, the role, the organization and who invited.")
            .WithErrors(AuthErrors.InvitationInvalid, AuthErrors.InvitationExpired);

        invitation.MapPost("/accept", AcceptAsync)
            .AllowAnonymous()
            .SignsIn()
            .OnlyOnConsoleHost()
            .WithSecretResponse()
            .WithName("invitation.accept")
            .WithSummary("Join with an invite link: make the account with your name and password, and sign in.")
            .WithErrors(AuthErrors.InvitationInvalid, AuthErrors.InvitationExpired, AuthErrors.InvitationEmailTaken, AuthErrors.HttpsRequired, AuthErrors.Busy, AuthErrors.CsrfFailed);
    }

    private static async Task<Results<Ok<InvitationPreview>, ProblemResult>> PreviewAsync(
        [FromHeader(Name = ApiHeaders.InvitationToken), Required] string token,
        NpgsqlDataSource database,
        IOrganizationDirectory organizations,
        IDryRunContext dryRun,
        AuthMetrics metrics,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var found = await FindAsync(database, InvitationTokens.HashOf(token), cancellationToken).ConfigureAwait(false);
        if (Refuse(found, time.GetUtcNow(), metrics, dryRun) is { } refused)
        {
            return refused;
        }

        var organization = await organizations.GetAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new ApiException(PlatformErrors.ServiceUnavailable, "The organization is still being set up.");
        return TypedResults.Ok(new InvitationPreview(found!.Email, found.Role, new InvitationOrganization(organization.Name), found.InvitedByName, found.ExpiresAt));
    }

    private static async Task<Results<Created<SessionBody>, ProblemResult>> AcceptAsync(
        AcceptInvitationRequest request,
        HttpContext http,
        SessionIssuer sessions,
        SessionTokens tokens,
        PasswordPolicy policy,
        PasswordHashGate hashes,
        NpgsqlDataSource database,
        IOrganizationDirectory organizations,
        IAuditWriter audit,
        ITenantContext tenant,
        IDryRunContext dryRun,
        AuthMetrics metrics,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (!HttpsGuard.Allows(http.Request))
        {
            return AuthErrors.HttpsRequired.Problem("Joining must be sent over HTTPS, or to localhost.");
        }

        if (!AccountName.TryCreate(request.Name, out var name, out var nameReason))
        {
            return PlatformErrors.ValidationFailed.Problem([new FieldError("body", "name", "invalid", nameReason)]);
        }

        // The cheap check runs before any password hash.
        var hash = InvitationTokens.HashOf(request.Token.Reveal());
        var found = await FindAsync(database, hash, cancellationToken).ConfigureAwait(false);
        if (Refuse(found, time.GetUtcNow(), metrics, dryRun) is { } refused)
        {
            return refused;
        }

        if (await policy.CheckAsync(request.Password, found!.Email, PasswordRules.ConsoleMinLength, checkBreaches: true, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return PlatformErrors.ValidationFailed.Problem([new FieldError("body", "password", refusal.Code, refusal.Reason)]);
        }

        var replaced = await SetupEndpoints.RejectStaleCookieAsync(http, tokens, time, cancellationToken).ConfigureAwait(false);
        string passwordHash;
        try
        {
            passwordHash = await hashes.HashAsync(request.Password, cancellationToken).ConfigureAwait(false);
        }
        catch (AuthBusyException)
        {
            return SessionEndpoints.Busy();
        }

        var organization = await organizations.GetAsync(cancellationToken).ConfigureAwait(false);
        var db = sessions.Db;
        Account account;
        StartedSession started;
        var ended = 0;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await InvitationEndpoints.LockEmailAsync(db, found.EmailNormalized, cancellationToken).ConfigureAwait(false);
            var invitation = await db.Invitations.FromSql($"SELECT * FROM auth.invitations WHERE token_hash = {hash!} FOR UPDATE")
                .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            var now = time.GetUtcNow();
            if (invitation is null || invitation.EmailNormalized != found.EmailNormalized)
            {
                Count(metrics, dryRun, "invalid");
                return AuthErrors.InvitationInvalid.Problem("This invite link matches no invitation.");
            }

            if (invitation.IsExpired(now))
            {
                Count(metrics, dryRun, "expired");
                return AuthErrors.InvitationExpired.Problem($"This invite link expired at {invitation.ExpiresAt:u}.");
            }

            if (await db.Accounts.AnyAsync(a => a.EmailNormalized == invitation.EmailNormalized, cancellationToken).ConfigureAwait(false))
            {
                return AuthErrors.InvitationEmailTaken.Problem("An account with this email exists already.");
            }

            account = Account.Create(AccountEmail.FromDatabase(invitation.Email, invitation.EmailNormalized), name!, passwordHash, invitation.Role, now);
            db.Accounts.Add(account);
            db.Invitations.Remove(invitation);
            if (replaced is not null)
            {
                ended = await sessions.EndAsync(replaced.SessionId, cancellationToken).ConfigureAwait(false);
            }

            started = await sessions.StartAsync(account.Id, now, http, cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            sessions.SetCaller(account, organization?.Id);
            await sessions.WriteEventAsync(transaction, InvitationAccepted.Definition, new InvitationAccepted(invitation.Id, account.Id, invitation.Role.ToName()), now, cancellationToken).ConfigureAwait(false);
            await InvitationEndpoints.WriteAuditAsync(db, audit, tenant, transaction, InvitationAccepted.Type, invitation, "before", now, cancellationToken).ConfigureAwait(false);
            await sessions.WriteEventAsync(transaction, AccountSignedIn.Definition, AccountSignedIn.Console(account.Id, started.Session.Id, ended + started.CapEvicted), now, cancellationToken).ConfigureAwait(false);
            await sessions.WriteAuditAsync(transaction, AccountSignedIn.Type, account.Id, null, now, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

            if (!dryRun.Active)
            {
                SessionCookie.Write(http.Response, started.Token.Text, started.Session.ExpiresAt, now);
                metrics.Invitation("accepted");
                metrics.SessionsEnded("replaced", ended);
                var logger = loggers.CreateLogger(typeof(AcceptEndpoints));
                LogAccepted(logger, invitation.Id, account.Id);
            }
        }

        return SetupEndpoints.ApiResultsCreated(sessions.BodyFor(started, account, null, dryRun.Active));
    }

    private static async Task<FoundInvitation?> FindAsync(NpgsqlDataSource database, byte[]? hash, CancellationToken cancellationToken)
    {
        if (hash is null)
        {
            return null;
        }

        await using var command = database.CreateCommand(FindByHash);
        command.Parameters.Add(new NpgsqlParameter { Value = hash, NpgsqlDbType = NpgsqlDbType.Bytea });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new FoundInvitation(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4))
            : null;
    }

    private static ProblemResult? Refuse(FoundInvitation? found, DateTimeOffset now, AuthMetrics metrics, IDryRunContext dryRun)
    {
        if (found is null)
        {
            Count(metrics, dryRun, "invalid");
            return AuthErrors.InvitationInvalid.Problem("This invite link matches no invitation.");
        }

        if (found.ExpiresAt <= now)
        {
            Count(metrics, dryRun, "expired");
            return AuthErrors.InvitationExpired.Problem($"This invite link expired at {found.ExpiresAt:u}.");
        }

        return null;
    }

    private static void Count(AuthMetrics metrics, IDryRunContext dryRun, string outcome)
    {
        if (!dryRun.Active)
        {
            metrics.Invitation(outcome);
        }
    }

    private sealed record FoundInvitation(string Email, string EmailNormalized, string Role, string? InvitedByName, DateTimeOffset ExpiresAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Invitation {InvitationId} accepted: the account {AccountId} joins once its member is added")]
    private static partial void LogAccepted(ILogger logger, InvitationId invitationId, AccountId accountId);
}
