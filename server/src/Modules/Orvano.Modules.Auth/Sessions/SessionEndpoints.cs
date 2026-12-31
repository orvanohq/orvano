using System.ComponentModel.DataAnnotations;
using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Auth.AccountReset;
using Orvano.Modules.Auth.CliLogins;
using Orvano.Modules.Auth.Domain;
using Orvano.Modules.Auth.Passwords;
using Orvano.Modules.Auth.Setup;
using Orvano.Modules.Auth.SignIn;
using Orvano.Wire.Events;

namespace Orvano.Modules.Auth.Sessions;

/// <summary>A console sign in.</summary>
internal sealed class SignInRequest
{
    /// <summary>The account's email, in any case.</summary>
    [Required]
    public required string Email { get; init; }

    /// <summary>The account's password.</summary>
    [Required]
    public required SecretValue Password { get; init; }
}

/// <summary>
/// The console session endpoints (spec 0010, "API surface"): <c>POST /v1/account/sessions</c> (sign in),
/// <c>GET /v1/account/session</c>, <c>DELETE /v1/account/session</c> (sign out) and <c>DELETE /v1/account/sessions</c>
/// (sign out everywhere).
/// </summary>
internal static partial class SessionEndpoints
{
    public static void Map(RouteGroupBuilder account)
    {
        account.MapPost("/sessions", SignInAsync)
            .AllowAnonymous()
            .SignsIn()
            .OnlyOnConsoleHost()
            .WithSecretResponse()
            .WithName("account.create_session")
            .WithSummary("Sign in to the console with an email and a password.")
            .WithErrors(AuthErrors.InvalidCredentials, AuthErrors.SignInThrottled, AuthErrors.HttpsRequired, AuthErrors.Busy, AuthErrors.CsrfFailed);

        account.MapGet("/session", GetSessionAsync)
            .RequiresSession()
            .AllowsCliLogin()
            .WithSecretResponse()
            .WithName("account.get_session")
            .WithSummary("Get the signed in account, its organization and the CSRF token for changes (null for a CLI login).");

        account.MapDelete("/session", SignOutAsync)
            .RequiresSession()
            .AllowsCliLogin()
            .WithName("account.delete_session")
            .WithSummary("Sign out of this session, or end this CLI login.")
            .WithErrors(AuthErrors.CsrfFailed);

        account.MapDelete("/sessions", SignOutEverywhereAsync)
            .RequiresSession()
            .WithName("account.delete_sessions")
            .WithSummary("Sign out of every session of the signed in account, this one included.")
            .WithErrors(AuthErrors.CsrfFailed);
    }

    private static async Task<Results<Created<SessionBody>, ProblemResult>> SignInAsync(
        SignInRequest request,
        HttpContext http,
        SessionIssuer sessions,
        SessionTokens tokens,
        SignInThrottle throttle,
        Security.AuthLimiter limiter,
        PasswordHashGate hashes,
        IMembershipDirectory members,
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
            return AuthErrors.HttpsRequired.Problem("Sign in must be sent over HTTPS, or to localhost.");
        }

        var logger = loggers.CreateLogger(typeof(SessionEndpoints));
        // The address first (spec 0101, AC-8), so one that guesses across accounts stops before it can lock them all.
        if (limiter.TakeConsoleAttempt(tenant.ClientIp) is { } wait)
        {
            Count(metrics, dryRun, "throttled");
            return Throttled(wait);
        }

        var emailKey = SignInThrottle.KeyFor(request.Email);
        var (reservation, ticket) = await throttle.ReserveAsync(emailKey, cancellationToken).ConfigureAwait(false);
        if (reservation is Reservation.Locked locked)
        {
            // No password was tried, so one locked email cannot use up a shared address.
            limiter.ReturnConsoleAttempt(tenant.ClientIp);
            Count(metrics, dryRun, "throttled");
            return Throttled(locked.RetryAfter);
        }

        var replaced = await SetupEndpoints.RejectStaleCookieAsync(http, tokens, time, cancellationToken).ConfigureAwait(false);
        var db = sessions.Db;
        // Anything that is not an email is no account: no lookup, the same dummy hash and the same answer.
        var account = AccountEmail.TryCreate(request.Email, out var email, out _)
            ? await db.Accounts.SingleOrDefaultAsync(a => a.EmailNormalized == email.Normalized, cancellationToken).ConfigureAwait(false)
            : null;

        PasswordCheck check;
        try
        {
            if (account is null)
            {
                await hashes.VerifyDummyAsync(request.Password, cancellationToken).ConfigureAwait(false);
                check = default;
            }
            else
            {
                check = await hashes.VerifyAsync(request.Password, account.PasswordHash, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (AuthBusyException)
        {
            limiter.ReturnConsoleAttempt(tenant.ClientIp);
            Count(metrics, dryRun, "busy");
            return Busy();
        }

        if (!check.Valid)
        {
            return await FailedAsync(account, ticket, reservation, audit, tenant, metrics, dryRun, time, logger, cancellationToken).ConfigureAwait(false);
        }

        var membership = await members.FindByAccountAsync(account!.Id, cancellationToken).ConfigureAwait(false);
        var signedInAt = time.GetUtcNow();
        var verifiedHash = account.PasswordHash;
        StartedSession started;
        var replacedCount = 0;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            // Spec 0024: a reset by email that committed after this password was checked wins; the old password no
            // longer signs in. The lock orders this sign in against a reset.
            if (await AccountResetStore.LockAccountAsync(db.Database.GetDbConnection(), SessionIssuer.Raw(transaction), account.Id, cancellationToken).ConfigureAwait(false) != verifiedHash)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return await FailedAsync(account, ticket, reservation, audit, tenant, metrics, dryRun, time, logger, cancellationToken).ConfigureAwait(false);
            }

            if (check.NeedsUpgrade)
            {
                try
                {
                    account.UpgradeHash(await hashes.HashAsync(request.Password, cancellationToken).ConfigureAwait(false));
                }
                catch (AuthBusyException)
                {
                    // An upgrade is bookkeeping: the next sign in does it.
                }
            }

            if (replaced is not null)
            {
                replacedCount = await sessions.EndAsync(replaced.SessionId, cancellationToken).ConfigureAwait(false);
            }

            started = await sessions.StartAsync(account.Id, signedInAt, http, cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            sessions.SetCaller(account, membership?.OrganizationId);
            await sessions.WriteEventAsync(transaction, AccountSignedIn.Definition,
                AccountSignedIn.Console(account.Id, started.Session.Id, replacedCount + started.CapEvicted), signedInAt, cancellationToken).ConfigureAwait(false);
            await sessions.WriteAuditAsync(transaction, AccountSignedIn.Type, account.Id, null, signedInAt, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        limiter.ReturnConsoleAttempt(tenant.ClientIp);
        await ticket.SucceededAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun.Active)
        {
            SessionCookie.Write(http.Response, started.Token.Text, started.Session.ExpiresAt, signedInAt);
            metrics.SignIn("success");
            metrics.SessionsEnded("replaced", replacedCount);
            metrics.SessionsEnded("cap", started.CapEvicted);
        }

        return SetupEndpoints.ApiResultsCreated(sessions.BodyFor(started, account, membership, dryRun.Active));
    }

    // A sign in that failed: the reserved attempt stays counted, a real account's failure is audited, and an unknown
    // email costs the same commit.
    private static async Task<ProblemResult> FailedAsync(Account? account, ThrottleTicket ticket, Reservation reservation, IAuditWriter audit, ITenantContext tenant,
        AuthMetrics metrics, IDryRunContext dryRun, TimeProvider time, ILogger logger, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (account is not null)
        {
            await ticket.AuditAsync(audit, new AuditEntry(AccountSignInFailed, "account", account.Id.ToString(), null, null, null, now, Anonymous: true), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await ticket.MatchAuditCostAsync(cancellationToken).ConfigureAwait(false);
        }

        var ip = tenant.ClientIp?.ToString() ?? "unknown";
        var who = account?.Id.ToString() ?? "unknown";
        LogFailed(logger, who, ip);
        if (reservation is Reservation.Counted { LockedNow: true })
        {
            LogLocked(logger, who, ip);
        }

        Count(metrics, dryRun, "invalid");
        return AuthErrors.InvalidCredentials.Problem("The email or the password is wrong.");
    }

    private static async Task<Ok<SessionBody>> GetSessionAsync(HttpContext http, IMembershipDirectory members, SessionIssuer sessions, CancellationToken cancellationToken)
    {
        if (http.Features.Get<CliCaller>()?.Session is { } cli)
        {
            // Spec 0031: a CLI login reads its own session; it has no CSRF token, since it sends no cookie.
            var cliMembership = await members.FindByAccountAsync(cli.AccountId, cancellationToken).ConfigureAwait(false);
            return TypedResults.Ok(SessionBody.From(cli.SessionId, cli.CreatedAt, cli.LastSeenAt, cli.ExpiresAt, sessions.Settings.CliSessions.IdleTimeout,
                new SessionAccount(cli.AccountId, cli.Email, cli.Name, cli.AccountCreatedAt), cliMembership, cli.PendingRole, null, AccountSessionKinds.Cli));
        }

        var session = Caller(http);
        var membership = await members.FindByAccountAsync(session.AccountId, cancellationToken).ConfigureAwait(false);
        return TypedResults.Ok(SessionBody.From(session.SessionId, session.CreatedAt, session.LastSeenAt, session.ExpiresAt, sessions.Settings.Sessions.IdleTimeout,
            new SessionAccount(session.AccountId, session.Email, session.Name, session.AccountCreatedAt), membership, session.PendingRole, session.CsrfToken));
    }

    private static Task<NoContent> SignOutAsync(HttpContext http, SessionIssuer sessions, IDryRunContext dryRun, AuthMetrics metrics, TimeProvider time, CancellationToken cancellationToken) =>
        EndSessionsAsync(http, sessions, dryRun, metrics, time, all: false, cancellationToken);

    private static Task<NoContent> SignOutEverywhereAsync(HttpContext http, SessionIssuer sessions, IDryRunContext dryRun, AuthMetrics metrics, TimeProvider time, CancellationToken cancellationToken) =>
        EndSessionsAsync(http, sessions, dryRun, metrics, time, all: true, cancellationToken);

    private static async Task<NoContent> EndSessionsAsync(HttpContext http, SessionIssuer sessions, IDryRunContext dryRun, AuthMetrics metrics, TimeProvider time, bool all, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (!all && http.Features.Get<CliCaller>()?.Session is { } cli)
        {
            // Spec 0031: orvano logout ends this CLI login only, and touches no cookie.
            int cliEnded;
            await using (var transaction = await sessions.Db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
            {
                cliEnded = await sessions.EndAsync(cli.SessionId, cancellationToken).ConfigureAwait(false);
                await sessions.WriteEventAsync(transaction, AccountSignedOut.Definition, new AccountSignedOut(cli.AccountId, false, cliEnded), now, cancellationToken).ConfigureAwait(false);
                await sessions.WriteAuditAsync(transaction, AccountSignedOut.Type, cli.AccountId, null, now, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (!dryRun.Active)
            {
                metrics.SessionsEnded("cli_sign_out", cliEnded);
            }

            return ApiResults.NoContent();
        }

        var session = Caller(http);
        int ended;
        await using (var transaction = await sessions.Db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            ended = all
                ? await sessions.EndAllAsync(session.AccountId, cancellationToken).ConfigureAwait(false)
                : await sessions.EndAsync(session.SessionId, cancellationToken).ConfigureAwait(false);
            await sessions.WriteEventAsync(transaction, AccountSignedOut.Definition, new AccountSignedOut(session.AccountId, all, ended), now, cancellationToken).ConfigureAwait(false);
            await sessions.WriteAuditAsync(transaction, AccountSignedOut.Type, session.AccountId, null, now, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!dryRun.Active)
        {
            SessionCookie.Clear(http.Response);
            metrics.SessionsEnded(all ? "sign_out_all" : "sign_out", ended);
        }

        return ApiResults.NoContent();
    }

    /// <summary>The audit action of a failed sign in against a real account. Audit only: no event.</summary>
    public const string AccountSignInFailed = "account.sign_in_failed";

    internal static ValidSession Caller(HttpContext http) =>
        http.Features.Get<SessionCaller>()?.Session ?? throw new InvalidOperationException("A /v1/account endpoint ran without a session caller; Authorize should have refused it.");

    internal static ProblemResult Throttled(TimeSpan retryAfter)
    {
        var seconds = ((long)retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        return AuthErrors.SignInThrottled.Problem($"Too many sign ins failed for this email. Try again in {Words(retryAfter)}.").WithHeader("Retry-After", seconds);
    }

    internal static ProblemResult Busy() =>
        AuthErrors.Busy.Problem("Too many passwords are being checked right now.").WithHeader("Retry-After", "1");

    private static string Words(TimeSpan wait) =>
        wait.TotalMinutes >= 1 ? $"{Math.Ceiling(wait.TotalMinutes):0} minutes" : $"{Math.Ceiling(wait.TotalSeconds):0} seconds";

    private static void Count(AuthMetrics metrics, IDryRunContext dryRun, string outcome)
    {
        if (!dryRun.Active)
        {
            metrics.SignIn(outcome);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "A console sign in failed for the account {AccountId}, from {ClientIp}")]
    private static partial void LogFailed(ILogger logger, string accountId, string clientIp);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Too many failed sign ins for the account {AccountId}; its email is locked for a while. Last attempt from {ClientIp}")]
    private static partial void LogLocked(ILogger logger, string accountId, string clientIp);
}
