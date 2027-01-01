using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Auth.AccountReset;
using Orvano.Modules.Auth.Domain;
using Orvano.Modules.Auth.Sessions;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;

namespace Orvano.Modules.Auth.CliLogins;

/// <summary>
/// The CLI's device code sign in (spec 0031, "API surface"), under <c>/v1/account/cli_logins</c>: start and exchange
/// (anonymous, for the CLI), and read, approve and deny (a console session, for the approval page).
/// </summary>
internal static partial class CliLoginEndpoints
{
    public const int MaxPendingPerAddress = 10;
    public const int MaxPendingPerInstance = 1_000;
    public const int SlowDownStep = 5;
    public const int MaxIntervalSeconds = 60;
    public const int MaxClientNameLength = 100;
    private const int MaxInsertTries = 3;

    public static void Map(RouteGroupBuilder account)
    {
        var group = account.MapGroup("/cli_logins");

        group.MapPost("", StartAsync)
            .AllowAnonymous()
            .IgnoresSession()
            .OnlyOnApiHost()
            .IgnoresIdempotencyKey()
            .WithSecretResponse()
            .WithName("cli_login.start")
            .WithSummary("Start a CLI sign in: get a code to approve in the console, and a device code to poll with.")
            .WithErrors(AuthErrors.HttpsRequired, AuthErrors.CliLoginThrottled);

        group.MapPost("/exchange", ExchangeAsync)
            .AllowAnonymous()
            .SignsIn()
            .OnlyOnApiHost()
            .IgnoresIdempotencyKey()
            .WithSecretResponse()
            .WithName("cli_login.exchange")
            .WithSummary("Poll a CLI sign in: once it is approved in the console, get the CLI's token, once.")
            .WithErrors(AuthErrors.HttpsRequired, AuthErrors.CliLoginPending, AuthErrors.CliLoginSlowDown, AuthErrors.CliLoginDenied, AuthErrors.CliLoginNotFound);

        group.MapGet("/{user_code}", GetAsync)
            .RequiresSession()
            .WithName("cli_login.get")
            .WithSummary("Look up a pending CLI sign in by the code its terminal shows.")
            .WithErrors(AuthErrors.CliLoginNotFound, AuthErrors.CliLoginThrottled);

        group.MapPost("/{user_code}/approve", (HttpContext http, [FromRoute(Name = "user_code")] string userCode, CliLoginDecider decider, CancellationToken cancellationToken) =>
                decider.DecideAsync(http, userCode, CliLoginStatus.Approved, cancellationToken))
            .RequiresSession()
            .WithName("cli_login.approve")
            .WithSummary("Approve a CLI sign in: the CLI then acts as you, with your role.")
            .WithErrors(AuthErrors.CliLoginNotFound, AuthErrors.CliLoginDecided, AuthErrors.CliLoginThrottled, AuthErrors.CsrfFailed);

        group.MapPost("/{user_code}/deny", (HttpContext http, [FromRoute(Name = "user_code")] string userCode, CliLoginDecider decider, CancellationToken cancellationToken) =>
                decider.DecideAsync(http, userCode, CliLoginStatus.Denied, cancellationToken))
            .RequiresSession()
            .WithName("cli_login.deny")
            .WithSummary("Deny a CLI sign in: the CLI gets no token.")
            .WithErrors(AuthErrors.CliLoginNotFound, AuthErrors.CliLoginDecided, AuthErrors.CliLoginThrottled, AuthErrors.CsrfFailed);
    }

    private static async Task<Results<Ok<CliLoginStartBody>, ProblemResult>> StartAsync(
        CliLoginStartRequest request,
        HttpContext http,
        SessionIssuer sessions,
        IKeyedHash keyedHash,
        PublicUrl publicUrl,
        ITenantContext tenant,
        IDryRunContext dryRun,
        IOptions<AuthOptions> options,
        AuthMetrics metrics,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (!HttpsGuard.Allows(http.Request))
        {
            return AuthErrors.HttpsRequired.Problem("A CLI sign in must be sent over HTTPS, or to localhost.");
        }

        if (ClientNameError(request.ClientName) is { } error)
        {
            return PlatformErrors.ValidationFailed.Problem(error);
        }

        var clientName = request.ClientName.Trim();
        var settings = options.Value.CliLogins;
        var now = time.GetUtcNow();
        var expiresAt = now + settings.Lifetime;
        var interval = (int)settings.PollInterval.TotalSeconds;
        var clientIp = CliLoginCodes.Stored(tenant.ClientIp);
        var network = CliLoginCodes.ThrottleNetwork(clientIp);
        var db = sessions.Db;
        NewDeviceCode? deviceCode = null;
        string? userCode = null;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var connection = db.Database.GetDbConnection();
            var raw = SessionIssuer.Raw(transaction);
            await CliLoginStore.LockAddressAsync(connection, raw, network, cancellationToken).ConfigureAwait(false);
            var fromAddress = await CliLoginStore.CountPendingAsync(connection, raw, network, now, cancellationToken).ConfigureAwait(false);
            var onInstance = fromAddress.Count >= MaxPendingPerAddress ? fromAddress : await CliLoginStore.CountAllPendingAsync(connection, raw, now, cancellationToken).ConfigureAwait(false);
            if (fromAddress.Count >= MaxPendingPerAddress || onInstance.Count >= MaxPendingPerInstance)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                var perAddress = fromAddress.Count >= MaxPendingPerAddress;
                Count(metrics, dryRun, "throttled");
                LogStartThrottled(loggers.CreateLogger(typeof(CliLoginEndpoints)), perAddress ? "address" : "instance", tenant.ClientIp);
                return Throttled((perAddress ? fromAddress : onInstance).OldestExpiresAt, now, perAddress
                    ? $"This address already has {MaxPendingPerAddress} CLI sign ins waiting for approval."
                    : "This instance already has too many CLI sign ins waiting for approval.");
            }

            var agent = http.Request.Headers.UserAgent.ToString() is { Length: > 0 } sent ? sent[..Math.Min(sent.Length, AccountSession.MaxUserAgentLength)] : null;
            for (var attempt = 0; attempt < MaxInsertTries && userCode is null; attempt++)
            {
                var device = CliLoginCodes.CreateDeviceCode();
                var user = CliLoginCodes.CreateUserCode();
                if (await CliLoginStore.TryInsertAsync(connection, raw, Guid.CreateVersion7(now), device.Hash, CliLoginCodes.HashUserCode(keyedHash, user),
                        clientName, clientIp, agent, interval, now, expiresAt, cancellationToken).ConfigureAwait(false))
                {
                    deviceCode = device;
                    userCode = user;
                }
            }

            if (userCode is null || deviceCode is null)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return PlatformErrors.ServiceUnavailable.Problem("No free CLI sign in code could be made. Try again.").WithHeader(ApiHeaders.RetryAfter, "1");
            }

            // A dry run rolls this back at the commit point: the codes answered were never stored.
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        Count(metrics, dryRun, "started");

        // On the API address, not the console's (spec 0105, AC-9): a CLI opens a browser only on the server the person
        // named, and that host sends the browser on to the console.
        return TypedResults.Ok(new CliLoginStartBody(deviceCode.Text, CliLoginCodes.Format(userCode), publicUrl.Origin + "/console/device/",
            expiresAt, (int)Math.Round(settings.Lifetime.TotalSeconds), interval));
    }

    private static async Task<Results<Ok<CliLoginRequestBody>, ProblemResult>> GetAsync(
        HttpContext http,
        [FromRoute(Name = "user_code")] string userCode,
        NpgsqlDataSource database,
        IKeyedHash keyedHash,
        CliLoginThrottle throttle,
        ITenantContext tenant,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var caller = SessionEndpoints.Caller(http);
        if (throttle.RetryAfter(caller.AccountId) is { } wait)
        {
            LogLookupThrottled(loggers.CreateLogger(typeof(CliLoginEndpoints)), caller.AccountId);
            return ThrottledLookups(wait);
        }

        if (!CliLoginCodes.TryNormalize(userCode, out var code))
        {
            throttle.Missed(caller.AccountId);
            return NotFound();
        }

        CliLoginRequestRow? row;
        await using (var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            row = await CliLoginStore.FindByUserCodeAsync(connection, null, CliLoginCodes.HashUserCode(keyedHash, code), forUpdate: false, cancellationToken).ConfigureAwait(false);
        }

        if (row is null || !row.IsLive(time.GetUtcNow()))
        {
            throttle.Missed(caller.AccountId);
            return NotFound();
        }

        // A decided request is not a miss: a refresh after a decision must not burn the counter (spec 0031, AC-2).
        return row.Status != CliLoginStatus.Pending ? NotFound() : TypedResults.Ok(BodyOf(row, code, tenant, row.Status));
    }

    private static async Task<Results<Ok<CliLoginTokenBody>, ProblemResult>> ExchangeAsync(
        CliLoginExchangeRequest request,
        HttpContext http,
        SessionIssuer sessions,
        IMembershipDirectory members,
        IDryRunContext dryRun,
        AuthMetrics metrics,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (!HttpsGuard.Allows(http.Request))
        {
            return AuthErrors.HttpsRequired.Problem("A CLI sign in must be sent over HTTPS, or to localhost.");
        }

        if (CliLoginCodes.HashDeviceCode(request.DeviceCode) is not { } hash)
        {
            return NotFound();
        }

        var now = time.GetUtcNow();
        var db = sessions.Db;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var connection = db.Database.GetDbConnection();
        var raw = SessionIssuer.Raw(transaction);

        // The account row lock orders this exchange against a password change or reset, and against another exchange for
        // the same account (the cap). It comes before the request's own lock, the order a reset takes the two in.
        var decidedBy = (await CliLoginStore.FindByDeviceCodeAsync(connection, raw, hash, forUpdate: false, cancellationToken).ConfigureAwait(false))?.AccountId;
        if (decidedBy is { } decider)
        {
            await AccountResetStore.LockAccountAsync(connection, raw, decider, cancellationToken).ConfigureAwait(false);
        }

        var row = await CliLoginStore.FindByDeviceCodeAsync(connection, raw, hash, forUpdate: true, cancellationToken).ConfigureAwait(false);
        if (row is null || !row.IsLive(now))
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return NotFound();
        }

        // RFC 8628 slow_down, with one second of tolerance for a CLI that sleeps exactly the interval.
        if (row.LastPolledAt is { } last && now - last < TimeSpan.FromSeconds(row.IntervalSeconds - 1))
        {
            var slower = Math.Min(row.IntervalSeconds + SlowDownStep, MaxIntervalSeconds);
            await CliLoginStore.PolledAsync(connection, raw, row.Id, now, slower, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            Count(metrics, dryRun, "slow_down");
            return AuthErrors.CliLoginSlowDown.Problem($"Polled sooner than every {row.IntervalSeconds} seconds; the interval is now {slower} seconds.")
                .WithHeader(ApiHeaders.RetryAfter, slower.ToString(CultureInfo.InvariantCulture));
        }

        await CliLoginStore.PolledAsync(connection, raw, row.Id, now, row.IntervalSeconds, cancellationToken).ConfigureAwait(false);

        // One decided since the first read answers this poll as pending too: its account is not locked, the next poll does it.
        if (row.Status == CliLoginStatus.Pending || row.AccountId != decidedBy)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return AuthErrors.CliLoginPending.Problem("Nobody has approved this CLI sign in yet.")
                .WithHeader(ApiHeaders.RetryAfter, row.IntervalSeconds.ToString(CultureInfo.InvariantCulture));
        }

        if (row.Status == CliLoginStatus.Denied || row.AccountId is not { } accountId)
        {
            await CliLoginStore.DeleteAsync(connection, raw, row.Id, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return AuthErrors.CliLoginDenied.Problem("This CLI sign in was denied in the console.");
        }

        // A password changed after the approval ends the approval.
        var account = await db.Accounts.SingleOrDefaultAsync(a => a.Id == accountId, cancellationToken).ConfigureAwait(false);
        if (account is null || account.PasswordChangedAt > row.DecidedAt)
        {
            await CliLoginStore.DeleteAsync(connection, raw, row.Id, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return NotFound();
        }

        var membership = await members.FindByAccountAsync(account.Id, cancellationToken).ConfigureAwait(false);
        sessions.SetCaller(account, membership?.OrganizationId);
        var started = await sessions.StartCliAsync(account.Id, row.ClientName, now, http, cancellationToken).ConfigureAwait(false);
        await CliLoginStore.DeleteAsync(connection, raw, row.Id, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await sessions.WriteEventAsync(transaction, AccountSignedIn.Definition,
            new AccountSignedIn(account.Id, started.Session.Id, started.Ended.Count, AccountSignedIn.ViaCli, row.ClientName, started.Ended), now, cancellationToken).ConfigureAwait(false);
        await sessions.WriteAuditAsync(transaction, AccountSignedIn.Type, account.Id,
            AuditDiff.Of(null, [("via", AccountSignedIn.ViaCli), ("client_name", row.ClientName), ("sessions_ended", started.Ended.Count)]), now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        if (!dryRun.Active)
        {
            metrics.CliLogin("exchanged");
            metrics.SessionsEnded("cli_cap", started.Ended.Count);
            var logger = loggers.CreateLogger(typeof(CliLoginEndpoints));
            LogExchanged(logger, account.Id, row.ClientName);
        }

        var body = SessionBody.From(started.Session.Id, started.Session.CreatedAt, started.Session.LastSeenAt, started.Session.ExpiresAt, sessions.Settings.CliSessions.IdleTimeout,
            SessionAccount.From(account), membership, account.PendingRole, null, AccountSessionKinds.Cli);
        return TypedResults.Ok(new CliLoginTokenBody(dryRun.Active ? null : started.Token.Reveal(), started.Ended.Count, started.Ended,
            body.Session, body.Account, body.Organization, body.Role, body.Access, null));
    }

    internal static CliLoginRequestBody BodyOf(CliLoginRequestRow row, string normalizedCode, ITenantContext tenant, string status) =>
        new(CliLoginCodes.Format(normalizedCode), row.ClientName, row.ClientIp?.ToString(), tenant.ClientIp?.ToString(), row.CreatedAt, row.ExpiresAt, status);

    internal static ProblemResult NotFound() =>
        AuthErrors.CliLoginNotFound.Problem("No CLI sign in request has this code, or it expired or was already used.");

    internal static ProblemResult ThrottledLookups(TimeSpan wait) =>
        AuthErrors.CliLoginThrottled.Problem("You looked up too many codes that do not exist. Check the code your terminal shows.")
            .WithHeader(ApiHeaders.RetryAfter, Math.Max(1, (long)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture));

    /// <summary>The client name's field error, or <see langword="null"/> when it is fine (spec 0031, AC-1).</summary>
    internal static FieldError? ClientNameError(string? name)
    {
        var trimmed = name?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            return new FieldError("body", "client_name", "required", "client_name is 1 to 100 characters.");
        }

        if (trimmed.Length > MaxClientNameLength)
        {
            return new FieldError("body", "client_name", "too_long", "client_name is at most 100 characters.");
        }

        foreach (var c in trimmed)
        {
            if (char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                return new FieldError("body", "client_name", "invalid_format", "client_name may not hold control, format (such as bidi overrides) or line break characters.");
            }
        }

        return null;
    }

    private static ProblemResult Throttled(DateTimeOffset? oldestExpiresAt, DateTimeOffset now, string detail)
    {
        var seconds = Math.Max(1, (long)Math.Ceiling(((oldestExpiresAt ?? now.AddSeconds(1)) - now).TotalSeconds));
        return AuthErrors.CliLoginThrottled.Problem(detail).WithHeader(ApiHeaders.RetryAfter, seconds.ToString(CultureInfo.InvariantCulture));
    }

    private static void Count(AuthMetrics metrics, IDryRunContext dryRun, string outcome)
    {
        if (!dryRun.Active)
        {
            metrics.CliLogin(outcome);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refused a CLI sign in start: too many waiting per {Scope}, from {ClientIp}")]
    private static partial void LogStartThrottled(ILogger logger, string scope, System.Net.IPAddress? clientIp);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The account {AccountId} looked up too many unknown CLI sign in codes")]
    internal static partial void LogLookupThrottled(ILogger logger, Orvano.Wire.Ids.AccountId accountId);

    [LoggerMessage(Level = LogLevel.Information, Message = "The account {AccountId} received a CLI login for {ClientName}")]
    private static partial void LogExchanged(ILogger logger, Orvano.Wire.Ids.AccountId accountId, string clientName);
}

/// <summary>Approve and deny (spec 0031, "Read, approve, deny"): one decision under the request's row lock.</summary>
internal sealed partial class CliLoginDecider(
    SessionIssuer sessions,
    IKeyedHash keyedHash,
    CliLoginThrottle throttle,
    ITenantContext tenant,
    IDryRunContext dryRun,
    AuthMetrics metrics,
    TimeProvider time,
    ILogger<CliLoginDecider> logger)
{
    public async Task<Results<Ok<CliLoginRequestBody>, ProblemResult>> DecideAsync(HttpContext http, string userCode, string status, CancellationToken cancellationToken)
    {
        var caller = SessionEndpoints.Caller(http);
        if (throttle.RetryAfter(caller.AccountId) is { } wait)
        {
            CliLoginEndpoints.LogLookupThrottled(logger, caller.AccountId);
            return CliLoginEndpoints.ThrottledLookups(wait);
        }

        if (!CliLoginCodes.TryNormalize(userCode, out var code))
        {
            throttle.Missed(caller.AccountId);
            return CliLoginEndpoints.NotFound();
        }

        var now = time.GetUtcNow();
        var db = sessions.Db;
        CliLoginRequestRow row;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            var connection = db.Database.GetDbConnection();
            var raw = SessionIssuer.Raw(transaction);
            var found = await CliLoginStore.FindByUserCodeAsync(connection, raw, CliLoginCodes.HashUserCode(keyedHash, code), forUpdate: true, cancellationToken).ConfigureAwait(false);
            if (found is null || !found.IsLive(now))
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                throttle.Missed(caller.AccountId);
                return CliLoginEndpoints.NotFound();
            }

            if (found.Status != CliLoginStatus.Pending)
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                return AuthErrors.CliLoginDecided.Problem($"This CLI sign in was already {found.Status}.");
            }

            row = found;
            await CliLoginStore.DecideAsync(connection, raw, row.Id, status, caller.AccountId, now, cancellationToken).ConfigureAwait(false);
            var approved = status == CliLoginStatus.Approved;
            var diff = AuditDiff.Of(null, [("client_name", row.ClientName), ("status", status)]);
            if (approved)
            {
                await sessions.WriteEventAsync(transaction, CliLoginApproved.Definition, new CliLoginApproved(caller.AccountId, row.ClientName), now, cancellationToken).ConfigureAwait(false);
                await sessions.WriteAuditAsync(transaction, CliLoginApproved.Type, caller.AccountId, diff, now, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await sessions.WriteEventAsync(transaction, CliLoginDenied.Definition, new CliLoginDenied(caller.AccountId, row.ClientName), now, cancellationToken).ConfigureAwait(false);
                await sessions.WriteAuditAsync(transaction, CliLoginDenied.Type, caller.AccountId, diff, now, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!dryRun.Active)
        {
            metrics.CliLogin(status);
            LogDecided(logger, caller.AccountId, status, row.ClientName, tenant.ClientIp);
        }

        return TypedResults.Ok(CliLoginEndpoints.BodyOf(row, code, tenant, status));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The account {AccountId} {Status} a CLI sign in for {ClientName} from {ClientIp}")]
    private static partial void LogDecided(ILogger logger, Orvano.Wire.Ids.AccountId accountId, string status, string clientName, System.Net.IPAddress? clientIp);
}
