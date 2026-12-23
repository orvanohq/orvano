using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Api.Requests;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Auth.AccountReset;
using Orvano.Modules.Auth.Domain;
using Orvano.Modules.Auth.Passwords;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.SignIn;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;

namespace Orvano.Modules.Auth.Accounts;

/// <summary>A change to the signed in account. Send only the fields to change.</summary>
internal sealed class UpdateAccountRequest
{
    /// <summary>A new name: 1 to 100 characters.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>A new password: 12 to 256 characters, not the email. Needs <c>current_password</c>.</summary>
    public Optional<SecretValue> NewPassword { get; init; }

    /// <summary>The current password. Required with <c>new_password</c>.</summary>
    public Optional<SecretValue> CurrentPassword { get; init; }
}

/// <summary>
/// <c>PATCH /v1/account</c> (spec 0010, "Update account"). A password change is guarded by the sign in throttle, ends
/// every session of the account, and gives the caller a new one (a new cookie and a new CSRF token).
/// </summary>
internal static class UpdateAccountEndpoint
{
    public static void Map(RouteGroupBuilder account)
    {
        account.MapPatch("", UpdateAsync)
            .RequiresSession()
            .WithName("account.update")
            .WithSummary("Change the signed in account's name or password.")
            .WithErrors(AuthErrors.CurrentPasswordWrong, AuthErrors.SignInThrottled, AuthErrors.Busy, AuthErrors.CsrfFailed);
    }

    private static async Task<Results<Ok<AccountBody>, ProblemResult>> UpdateAsync(
        UpdateAccountRequest request,
        HttpContext http,
        SessionIssuer sessions,
        SignInThrottle throttle,
        Security.AuthLimiter limiter,
        ITenantContext tenant,
        PasswordPolicy policy,
        PasswordHashGate hashes,
        IAuditWriter audit,
        IDryRunContext dryRun,
        AuthMetrics metrics,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        var caller = SessionEndpoints.Caller(http);
        var db = sessions.Db;
        var account = await db.Accounts.SingleAsync(a => a.Id == caller.AccountId, cancellationToken).ConfigureAwait(false);

        var errors = new List<FieldError>();
        string? newName = null;
        if (request.Name.HasValue && !AccountName.TryCreate(request.Name.Value, out newName, out var nameReason))
        {
            errors.Add(new FieldError("body", "name", "invalid", nameReason));
        }

        var changePassword = request.NewPassword is { HasValue: true, Value: not null };
        if (changePassword)
        {
            if (await policy.CheckAsync(request.NewPassword.Value!, account.Email, PasswordRules.ConsoleMinLength, checkBreaches: true, cancellationToken).ConfigureAwait(false) is { } refusal)
            {
                errors.Add(new FieldError("body", "new_password", refusal.Code, refusal.Reason));
            }

            if (request.CurrentPassword is not { HasValue: true, Value: not null })
            {
                errors.Add(new FieldError("body", "current_password", "required", "The current password is required to set a new one."));
            }
            else if (!PasswordRules.IsOversized(request.NewPassword.Value!) && !PasswordRules.IsOversized(request.CurrentPassword.Value!)
                && PasswordRules.Normalize(request.NewPassword.Value!) == PasswordRules.Normalize(request.CurrentPassword.Value!))
            {
                errors.Add(new FieldError("body", "new_password", "invalid", "The new password must differ from the current one."));
            }
        }

        if (request.NewPassword is { HasValue: true, Value: null })
        {
            errors.Add(new FieldError("body", "new_password", "invalid_type", "This field may not be null."));
        }

        if (request.Name is { HasValue: true, Value: null })
        {
            errors.Add(new FieldError("body", "name", "invalid_type", "This field may not be null."));
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        string? newHash = null;
        var verifiedHash = account.PasswordHash;
        ThrottleTicket? ticket = null;
        if (changePassword)
        {
            if (limiter.TakeConsoleAttempt(tenant.ClientIp) is { } wait)
            {
                return SessionEndpoints.Throttled(wait);
            }

            (var reservation, ticket) = await throttle.ReserveAsync(SignInThrottle.KeyFor(account.Email), cancellationToken).ConfigureAwait(false);
            if (reservation is Reservation.Locked locked)
            {
                limiter.ReturnConsoleAttempt(tenant.ClientIp);
                return SessionEndpoints.Throttled(locked.RetryAfter);
            }

            var verified = false;
            try
            {
                var check = await hashes.VerifyAsync(request.CurrentPassword.Value!, account.PasswordHash, cancellationToken).ConfigureAwait(false);
                if (!check.Valid)
                {
                    return await WrongPasswordAsync(ticket, audit, account, time, cancellationToken).ConfigureAwait(false);
                }

                verified = true;
                newHash = await hashes.HashAsync(request.NewPassword.Value!, cancellationToken).ConfigureAwait(false);
            }
            catch (AuthBusyException)
            {
                limiter.ReturnConsoleAttempt(tenant.ClientIp);
                if (verified)
                {
                    await ticket.SucceededAsync(cancellationToken).ConfigureAwait(false);
                }

                return SessionEndpoints.Busy();
            }
        }

        var now = time.GetUtcNow();
        StartedSession? replacement = null;
        var ended = 0;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            if (newHash is not null)
            {
                // Spec 0024: a reset by email that committed after the current password was checked wins; the old
                // password no longer proves anything. The lock also orders this change against a reset.
                var connection = db.Database.GetDbConnection();
                var raw = SessionIssuer.Raw(transaction);
                if (await AccountResetStore.LockAccountAsync(connection, raw, account.Id, cancellationToken).ConfigureAwait(false) != verifiedHash)
                {
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return await WrongPasswordAsync(ticket!, audit, account, time, cancellationToken).ConfigureAwait(false);
                }

                await AccountResetStore.DeleteAsync(connection, raw, account.Id, cancellationToken).ConfigureAwait(false);
            }

            var before = account.Name;
            var renamed = newName is not null && newName != account.Name;
            if (renamed)
            {
                account.Rename(newName!, now);
            }

            if (newHash is not null)
            {
                account.SetPassword(newHash, now);
                ended = await sessions.EndAllAsync(account.Id, cancellationToken).ConfigureAwait(false);
                replacement = await sessions.StartAsync(account.Id, now, http, cancellationToken).ConfigureAwait(false);
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            if (renamed)
            {
                await sessions.WriteEventAsync(transaction, AccountUpdated.Definition, new AccountUpdated(account.Id, ["name"]), now, cancellationToken).ConfigureAwait(false);
                await sessions.WriteAuditAsync(transaction, AccountUpdated.Type, account.Id, SessionIssuer.NameDiff(before, account.Name), now, cancellationToken).ConfigureAwait(false);
            }

            if (newHash is not null)
            {
                await sessions.WriteEventAsync(transaction, AccountPasswordChanged.Definition, new AccountPasswordChanged(account.Id, ended), now, cancellationToken).ConfigureAwait(false);
                await sessions.WriteAuditAsync(transaction, AccountPasswordChanged.Type, account.Id, null, now, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (ticket is not null)
        {
            limiter.ReturnConsoleAttempt(tenant.ClientIp);
            await ticket.SucceededAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!dryRun.Active && replacement is not null)
        {
            SessionCookie.Write(http.Response, replacement.Token.Text, replacement.Session.ExpiresAt, now);
            metrics.SessionsEnded("password", ended);
        }

        return TypedResults.Ok(AccountBody.From(account));
    }

    // A wrong current password: the reserved attempt stays counted and the failure is audited.
    private static async Task<ProblemResult> WrongPasswordAsync(ThrottleTicket ticket, IAuditWriter audit, Account account, TimeProvider time, CancellationToken cancellationToken)
    {
        await ticket.AuditAsync(audit, new AuditEntry(SessionEndpoints.AccountSignInFailed, "account", account.Id.ToString(), null, null, null, time.GetUtcNow()), cancellationToken).ConfigureAwait(false);
        return AuthErrors.CurrentPasswordWrong.Problem("The current password is wrong.");
    }
}
