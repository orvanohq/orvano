using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.Domain;
using Orvano.Modules.Auth.EmailLinks;
using Orvano.Modules.Auth.Passwords;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.Setup;
using Orvano.Modules.Auth.SignIn;
using Orvano.Wire;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.AccountReset;

/// <summary>A request for a console password reset link.</summary>
internal sealed class AccountRecoveryRequest
{
    /// <summary>The account's email, in any case. The answer is the same whether or not an account has it.</summary>
    [Required]
    public required string Email { get; init; }
}

/// <summary>A new console password, set with the token from a reset link.</summary>
internal sealed class AccountResetRequest
{
    /// <summary>The token from the reset link: the part after <c>#</c> in <c>/console/reset-password/#orc_…</c>.</summary>
    [Required]
    public required SecretValue Token { get; init; }

    /// <summary>The new password: 12 to 256 characters, not the email.</summary>
    [Required]
    public required SecretValue Password { get; init; }
}

/// <summary>
/// <c>account.send_password_reset</c> and <c>account.reset_password</c> (spec 0024, "Recovery" and "Reset"): anyone may
/// ask for a console reset email and gets the same <c>202</c> whether or not an account has the email; the link's
/// holder sets a new password, which ends every session of the account and signs in on a new one.
/// </summary>
internal static partial class AccountResetEndpoints
{
    /// <summary>While a link is live, the least time before a new one replaces it.</summary>
    public static readonly TimeSpan ResendAfter = TimeSpan.FromMinutes(15);

    /// <summary>The console page a reset link opens; the token rides in the fragment.</summary>
    public const string ResetPath = "/console/reset-password/#";

    public static void Map(RouteGroupBuilder account)
    {
        account.MapPost("/password/recovery", RecoverAsync)
            .AllowAnonymous()
            .IgnoresSession()
            .OnlyOnConsoleHost()
            .ChecksPublicOrigin()
            .WithName("account.send_password_reset")
            .WithSummary("Email a console password reset link to the account with this email. The answer is the same whether or not an account has the email, and a live link is replaced at most every 15 minutes.")
            .WithErrors(AuthErrors.AccountEmailNotConfigured, AuthErrors.RateLimited, AuthErrors.CsrfFailed);

        account.MapPost("/password/reset", ResetAsync)
            .AllowAnonymous()
            .SignsIn()
            .OnlyOnConsoleHost()
            .ChecksPublicOrigin()
            .WithSecretResponse()
            .WithName("account.reset_password")
            .WithSummary("Set a new console password with the token from a reset link. Every session of the account ends, and it is signed in on a new session.")
            .WithErrors(AuthErrors.AccountResetTokenInvalid, CredentialErrors.TokenLookupsLimited, AuthErrors.HttpsRequired, AuthErrors.Busy, AuthErrors.CsrfFailed);
    }

    private static async Task<Results<Accepted, ProblemResult>> RecoverAsync(
        AccountRecoveryRequest request,
        TenantContextHolder tenant,
        NpgsqlDataSource database,
        IAccountEmails emails,
        Security.AuthLimiter limiter,
        [FromKeyedServices(RejectionLimiter.AccountTokens)] RejectionLimiter resetTokens,
        IOrganizationDirectory organizations,
        IMembershipDirectory members,
        PublicUrl publicUrl,
        IOutboxWriter outbox,
        IAuditWriter audit,
        IdempotencyClaim idempotency,
        ChangeCommitter committer,
        IDryRunContext dryRun,
        IOptions<AuthOptions> options,
        AuthMetrics metrics,
        TimeProvider time,
        ILogger<AccountResetLog> logger,
        CancellationToken cancellationToken)
    {
        if (!AccountEmail.TryCreate(request.Email, out var email, out var reason))
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "email", "invalid_format", reason));
        }

        // Spec 0026, AC-11: the instance wide recovery limits, before any read, the same for a known and an unknown email.
        if (limiter.CheckInstance(tenant.ClientIp, email.Normalized) is { } limited)
        {
            return limited;
        }

        if (!await emails.IsConfiguredAsync(cancellationToken).ConfigureAwait(false))
        {
            return AuthErrors.AccountEmailNotConfigured.Problem("This instance has no SMTP settings, so it cannot email a reset link.");
        }

        // Whoever asked is unknown: the event row's actor is system, its audit row's anonymous. Set on every path, so a
        // replayed Idempotency-Key answers alike for known and unknown emails.
        tenant.Set(Actor.System);
        var organization = await organizations.GetAsync(cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var account = organization is null ? null : await FindAccountAsync(connection, transaction, email.Normalized, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            Count(metrics, dryRun, "unknown_email");
            LogUnknown(logger);
            return TypedResults.Accepted((string?)null);
        }

        var (accountId, to) = account.Value;
        if (await AccountResetStore.FindByAccountAsync(connection, transaction, accountId, cancellationToken).ConfigureAwait(false) is { } live
            && live.IsLive(now) && now - live.CreatedAt < ResendAfter)
        {
            // A live link younger than 15 minutes stays: no new email, nothing written.
            await idempotency.MarkCommittedAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
            Count(metrics, dryRun, "suppressed");
            return TypedResults.Accepted((string?)null);
        }

        var membership = await members.FindByAccountAsync(accountId, cancellationToken).ConfigureAwait(false);
        var token = ResetToken.Generate();
        var expiresAt = now + options.Value.AccountEmails.PasswordResetLifetime;
        var emailId = await emails.QueueAsync(connection, transaction,
            new AccountEmailRequest(AccountEmailKind.PasswordReset, to, publicUrl.Console(ResetPath + token.Reveal()), expiresAt, organization!.Name, accountId, null, null, null),
            cancellationToken).ConfigureAwait(false);
        await AccountResetStore.ReplaceAsync(connection, transaction, accountId, token, emailId, now, expiresAt, cancellationToken).ConfigureAwait(false);
        var organizationId = membership?.OrganizationId;
        await outbox.WriteAsync(connection, transaction, AccountPasswordResetRequested.Definition, organizationId, null, null,
            new AccountPasswordResetRequested(accountId, emailId, expiresAt), now, cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(connection, transaction, new AuditEntry(AccountPasswordResetRequested.Type, "account", accountId.ToString(),
            AuditDiff.Of(null, [("expires_at", expiresAt)]), organizationId, null, now, Anonymous: true), cancellationToken).ConfigureAwait(false);
        await committer.CommitAsync(transaction, cancellationToken).ConfigureAwait(false);
        Count(metrics, dryRun, "requested");
        if (!dryRun.Active)
        {
            resetTokens.RememberIssued(token.Hash);
            LogRequested(logger, accountId);
        }

        return TypedResults.Accepted((string?)null);
    }

    private static async Task<Results<Created<SessionBody>, ProblemResult>> ResetAsync(
        AccountResetRequest request,
        HttpContext http,
        TenantContextHolder tenant,
        SessionIssuer sessions,
        SessionTokens tokens,
        NpgsqlDataSource database,
        IMembershipDirectory members,
        PasswordPolicy policy,
        PasswordHashGate hashes,
        [FromKeyedServices(RejectionLimiter.AccountTokens)] RejectionLimiter limiter,
        IDryRunContext dryRun,
        AuthMetrics metrics,
        TimeProvider time,
        ILogger<AccountResetLog> logger,
        CancellationToken cancellationToken)
    {
        if (!HttpsGuard.Allows(http.Request))
        {
            return AuthErrors.HttpsRequired.Problem("A password reset must be sent over HTTPS, or to localhost.");
        }

        // A token of the wrong shape costs no read and no count.
        if (!ResetToken.TryParse(request.Token.Reveal(), out var token))
        {
            return Invalid(metrics, dryRun);
        }

        var ip = tenant.ClientIp;
        if (!limiter.Allows(ip, token.Hash))
        {
            return EmailLinkFlow.Limited(limiter);
        }

        var db = sessions.Db;
        var found = await FindAsync(database, token, cancellationToken).ConfigureAwait(false);
        var account = found is not null && found.IsLive(time.GetUtcNow())
            ? await db.Accounts.SingleOrDefaultAsync(a => a.Id == found.AccountId, cancellationToken).ConfigureAwait(false)
            : null;
        if (account is null)
        {
            limiter.Rejected(ip, token.Hash);
            return Invalid(metrics, dryRun);
        }

        var membership = await members.FindByAccountAsync(account.Id, cancellationToken).ConfigureAwait(false);

        // A refused password leaves the token usable and counts nothing; it goes before the hash gate on purpose.
        if (await policy.CheckAsync(request.Password, account.Email, PasswordRules.ConsoleMinLength, checkBreaches: true, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            return PlatformErrors.ValidationFailed.Problem(new FieldError("body", "password", refusal.Code, refusal.Reason));
        }

        string hash;
        try
        {
            hash = await hashes.HashAsync(request.Password, cancellationToken).ConfigureAwait(false);
        }
        catch (AuthBusyException)
        {
            return SessionEndpoints.Busy();
        }

        var replaced = await SetupEndpoints.RejectStaleCookieAsync(http, tokens, time, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        StartedSession started;
        int ended;
        var replacedCount = 0;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            // Lock order: the account, then the reset row; then check again, since another reset or a newer link may have won.
            var connection = db.Database.GetDbConnection();
            var raw = SessionIssuer.Raw(transaction);
            var current = await AccountResetStore.LockAccountAsync(connection, raw, account.Id, cancellationToken).ConfigureAwait(false);
            var row = current is null ? null : await AccountResetStore.FindAsync(connection, raw, token, forUpdate: true, cancellationToken).ConfigureAwait(false);
            if (row is null || row.AccountId != account.Id || !row.IsLive(now))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                limiter.Rejected(ip, token.Hash);
                return Invalid(metrics, dryRun);
            }

            account.SetPassword(hash, now);
            await AccountResetStore.DeleteAsync(connection, raw, account.Id, cancellationToken).ConfigureAwait(false);
            ended = await sessions.EndAllAsync(account.Id, cancellationToken).ConfigureAwait(false);
            if (replaced is not null && replaced.AccountId != account.Id)
            {
                replacedCount = await sessions.EndAsync(replaced.SessionId, cancellationToken).ConfigureAwait(false);
            }

            started = await sessions.StartAsync(account.Id, now, http, cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            sessions.SetCaller(account, membership?.OrganizationId);
            await sessions.WriteEventAsync(transaction, AccountPasswordReset.Definition,
                new AccountPasswordReset(account.Id, ended, AccountPasswordReset.ViaEmail), now, cancellationToken).ConfigureAwait(false);
            await sessions.WriteAuditAsync(transaction, AccountPasswordReset.Type, account.Id, ResetDiff(AccountPasswordReset.ViaEmail, ended), now, cancellationToken).ConfigureAwait(false);
            await sessions.WriteEventAsync(transaction, AccountSignedIn.Definition,
                AccountSignedIn.Console(account.Id, started.Session.Id, replacedCount + started.CapEvicted), now, cancellationToken).ConfigureAwait(false);
            await sessions.WriteAuditAsync(transaction, AccountSignedIn.Type, account.Id, null, now, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!dryRun.Active)
        {
            // A completed reset lifts the sign in lock on the email (spec 0010, AC-7). Bookkeeping: a failure is logged.
            try
            {
                await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
                await SignInThrottle.ClearAsync(connection, null, SignInThrottle.KeyFor(account.Email), cancellationToken).ConfigureAwait(false);
            }
            catch (NpgsqlException exception)
            {
                LogClearFailed(logger, exception, account.Id);
            }

            SessionCookie.Write(http.Response, started.Token.Text, started.Session.ExpiresAt, now);
            metrics.AccountPasswordReset("reset");
            metrics.SessionsEnded("reset", ended);
            metrics.SessionsEnded("replaced", replacedCount);
            metrics.SessionsEnded("cap", started.CapEvicted);
            LogReset(logger, account.Id, ended);
        }

        return SetupEndpoints.ApiResultsCreated(sessions.BodyFor(started, account, membership, dryRun.Active));
    }

    /// <summary>The audit diff of <c>account.password_reset</c>: <c>after</c> holds <c>via</c> and <c>sessions_ended</c>.</summary>
    public static System.Text.Json.JsonElement ResetDiff(string via, int sessionsEnded) =>
        AuditDiff.Of(null, [("via", via), ("sessions_ended", sessionsEnded)]);

    private static ProblemResult Invalid(AuthMetrics metrics, IDryRunContext dryRun)
    {
        Count(metrics, dryRun, "invalid_token");
        return AuthErrors.AccountResetTokenInvalid.Problem("The reset link is not valid.");
    }

    private static void Count(AuthMetrics metrics, IDryRunContext dryRun, string outcome)
    {
        if (!dryRun.Active)
        {
            metrics.AccountPasswordReset(outcome);
        }
    }

    // The account with this email, locked, with its stored email (the address the link goes to).
    private static async Task<(AccountId Id, string Email)?> FindAccountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string normalized, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT id, email FROM auth.accounts WHERE email_normalized = $1 FOR UPDATE", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = normalized, NpgsqlDbType = NpgsqlDbType.Text });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? (AccountId.From(reader.GetGuid(0)), reader.GetString(1)) : null;
    }

    // The reset row by the token's hash, read with no lock on its own connection.
    private static async Task<AccountResetRow?> FindAsync(NpgsqlDataSource database, ResetToken token, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await AccountResetStore.FindAsync(connection, null, token, forUpdate: false, cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "A console password reset was asked for an email no account has")]
    private static partial void LogUnknown(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "A console password reset link was queued for the account {AccountId}")]
    private static partial void LogRequested(ILogger logger, AccountId accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "The account {AccountId} reset its password by email; {Ended} sessions ended")]
    private static partial void LogReset(ILogger logger, AccountId accountId, int ended);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not clear the sign in lock of the account {AccountId} after its password reset")]
    private static partial void LogClearFailed(ILogger logger, Exception exception, AccountId accountId);
}

/// <summary>The log category of the console password reset endpoints.</summary>
internal sealed class AccountResetLog;
