using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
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
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Auth.Domain;
using Orvano.Modules.Auth.Passwords;
using Orvano.Modules.Auth.Sessions;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Events;

namespace Orvano.Modules.Auth.Setup;

/// <summary>Whether the instance has its admin yet, and whether it is a local dev instance.</summary>
/// <param name="Claimed">Whether someone has claimed the instance with the setup token.</param>
/// <param name="LocalDev">Whether this is a local dev instance started by <c>orvano dev</c> (spec 0059), so the console can say so.</param>
internal sealed record SetupStatus(bool Claimed, bool LocalDev);

/// <summary>The first run form: the setup token from the logs, the admin's account, and the organization name.</summary>
internal sealed class ClaimRequest
{
    /// <summary>The setup token from the logs. Case, spaces and dashes do not matter.</summary>
    [Required]
    public required SecretValue SetupToken { get; init; }

    /// <summary>The admin's email: 3 to 254 characters with one @.</summary>
    [Required]
    public required string Email { get; init; }

    /// <summary>The admin's name: 1 to 100 characters.</summary>
    [Required]
    public required string Name { get; init; }

    /// <summary>The admin's password: 12 to 256 characters, not the email.</summary>
    [Required]
    public required SecretValue Password { get; init; }

    /// <summary>The organization's name: 1 to 63 characters.</summary>
    [Required]
    public required string OrganizationName { get; init; }
}

/// <summary><c>GET /v1/setup</c> and <c>POST /v1/setup/claim</c> (spec 0010, "Claim").</summary>
internal static partial class SetupEndpoints
{
    public const string SessionLocation = "/v1/account/session";

    // A constant key for "orvano.setup", so two claims never interleave.
    private const string ClaimLock = "SELECT pg_advisory_xact_lock(hashtext('orvano.setup'))";

    public static void Map(RouteGroupBuilder v1)
    {
        var setup = v1.MapGroup("/setup").WithSurface(ApiSurface.Management).AllowAnonymous();

        setup.MapGet("", GetStatusAsync)
            .WithName("setup.get_status")
            .WithSummary("Find out whether this instance has its admin yet.");

        setup.MapPost("/claim", ClaimAsync)
            .SignsIn()
            .OnlyOnConsoleHost()
            .WithSecretResponse()
            .WithName("setup.claim")
            .WithSummary("Claim a new instance with the setup token from its logs, and become its admin.")
            .WithErrors(AuthErrors.SetupTokenInvalid, AuthErrors.SetupAlreadyClaimed, AuthErrors.HttpsRequired, AuthErrors.Busy, AuthErrors.CsrfFailed);
    }

    private static async Task<Ok<SetupStatus>> GetStatusAsync(
        SetupTokenHolder holder,
        NpgsqlDataSource database,
        IOptions<ApiOptions> api,
        CancellationToken cancellationToken)
    {
        var localDev = api.Value.LocalDev;

        // A claim never goes back, so a claimed holder answers without the database.
        if (holder.State == SetupTokenState.Claimed)
        {
            return TypedResults.Ok(new SetupStatus(true, localDev));
        }

        try
        {
            await using var command = database.CreateCommand("SELECT EXISTS (SELECT 1 FROM auth.instance)");
            return TypedResults.Ok(new SetupStatus((bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!, localDev));
        }
        catch (Exception exception) when (IdentifyStage.IsDatabaseFailure(exception) && holder.State == SetupTokenState.Token)
        {
            return TypedResults.Ok(new SetupStatus(false, localDev));
        }
    }

    private static async Task<Results<Created<SessionBody>, ProblemResult>> ClaimAsync(
        ClaimRequest request,
        HttpContext http,
        SetupTokenHolder holder,
        PasswordPolicy policy,
        PasswordHashGate hashes,
        SessionIssuer sessions,
        SessionTokens tokens,
        ITenantContext tenant,
        IDryRunContext dryRun,
        AuthMetrics metrics,
        TimeProvider time,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (!HttpsGuard.Allows(http.Request))
        {
            return AuthErrors.HttpsRequired.Problem("The claim must be sent over HTTPS, or to localhost.");
        }

        await RejectStaleCookieAsync(http, tokens, time, cancellationToken).ConfigureAwait(false);

        var errors = new List<FieldError>();
        if (!AccountEmail.TryCreate(request.Email, out var email, out var emailReason))
        {
            errors.Add(new FieldError("body", "email", "invalid_format", emailReason));
        }

        if (!AccountName.TryCreate(request.Name, out var name, out var nameReason))
        {
            errors.Add(new FieldError("body", "name", "invalid", nameReason));
        }

        if (await policy.CheckAsync(request.Password, request.Email ?? "", PasswordRules.ConsoleMinLength, checkBreaches: true, cancellationToken).ConfigureAwait(false) is { } refusal)
        {
            errors.Add(new FieldError("body", "password", refusal.Code, refusal.Reason));
        }

        var organizationName = (request.OrganizationName ?? "").Trim();
        if (organizationName.EnumerateRunes().Count() is 0 or > 63 || organizationName.Any(char.IsControl))
        {
            errors.Add(new FieldError("body", "organization_name", "invalid", "An organization name is 1 to 63 characters, with no control characters."));
        }

        if (errors.Count > 0)
        {
            return PlatformErrors.ValidationFailed.Problem([.. errors]);
        }

        var logger = loggers.CreateLogger(typeof(SetupEndpoints));
        // One read of the holder: reading the state and then the token apart let a claim that committed in between
        // turn a right token into a wrong one (403 instead of 409).
        switch (holder.Check(request.SetupToken.Reveal()))
        {
            case SetupTokenCheck.NotReady:
                return PlatformErrors.ServiceUnavailable.Problem("Orvano is still starting. Try again in a few seconds.").WithHeader("Retry-After", "5");
            case SetupTokenCheck.Claimed:
                CountClaim(metrics, dryRun, "already_claimed");
                return AuthErrors.SetupAlreadyClaimed.Problem("This instance already has its admin account.");
            case SetupTokenCheck.Wrong:
                LogWrongToken(logger, tenant.ClientIp?.ToString() ?? "unknown");
                CountClaim(metrics, dryRun, "token_invalid");
                return AuthErrors.SetupTokenInvalid.Problem("The setup token does not match.");
        }

        string hash;
        try
        {
            hash = await hashes.HashAsync(request.Password, cancellationToken).ConfigureAwait(false);
        }
        catch (AuthBusyException)
        {
            return AuthErrors.Busy.Problem("Too many passwords are being checked right now.").WithHeader("Retry-After", "1");
        }

        var db = sessions.Db;
        var now = time.GetUtcNow();
        Account account;
        StartedSession started;
        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await db.Database.ExecuteSqlRawAsync(ClaimLock, cancellationToken).ConfigureAwait(false);
            if (await db.Instance.AnyAsync(cancellationToken).ConfigureAwait(false))
            {
                // Another process claimed it: this one stops holding a token too.
                holder.SetClaimed();
                CountClaim(metrics, dryRun, "already_claimed");
                return AuthErrors.SetupAlreadyClaimed.Problem("This instance already has its admin account.");
            }

            account = Account.Create(email!, name!, hash, ApiRole.Admin, now);
            db.Accounts.Add(account);
            db.Instance.Add(new InstanceClaimRow { AccountId = account.Id, OrganizationName = organizationName, ClaimedAt = now });
            started = await sessions.StartAsync(account.Id, now, http, cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            sessions.SetCaller(account, null);
            await sessions.WriteEventAsync(transaction, InstanceClaimed.Definition, new InstanceClaimed(account.Id, organizationName), now, cancellationToken).ConfigureAwait(false);
            await sessions.WriteAuditAsync(transaction, InstanceClaimed.Type, account.Id, null, now, cancellationToken).ConfigureAwait(false);
            await sessions.WriteEventAsync(transaction, AccountSignedIn.Definition, AccountSignedIn.Console(account.Id, started.Session.Id, started.CapEvicted), now, cancellationToken).ConfigureAwait(false);
            await sessions.WriteAuditAsync(transaction, AccountSignedIn.Type, account.Id, null, now, cancellationToken).ConfigureAwait(false);

            // In a dry run the commit point rolls back: nothing is kept, and the token stays.
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!dryRun.Active)
        {
            holder.SetClaimed();
            SessionCookie.Write(http.Response, started.Token.Text, started.Session.ExpiresAt, now);
            metrics.Claim("success");
            LogClaimed(logger, account.Id);
        }

        return ApiResultsCreated(sessions.BodyFor(started, account, null, dryRun.Active));
    }

    /// <summary>
    /// The claim and sign in check the request's cookie themselves: a rejected one is noted so any answer other than
    /// <c>2xx</c> clears it. A lookup that could not run counts as no cookie, but is not noted, so the cookie stays.
    /// </summary>
    internal static async Task<ValidSession?> RejectStaleCookieAsync(HttpContext http, SessionTokens tokens, TimeProvider time, CancellationToken cancellationToken)
    {
        if (SessionCookie.Read(http.Request) is not { } cookie)
        {
            return null;
        }

        ValidSession? session;
        try
        {
            session = await tokens.FindValidAsync(cookie, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (IdentifyStage.IsDatabaseFailure(exception))
        {
            // Could not check is not rejected: keep the cookie.
            return null;
        }

        if (session is null)
        {
            http.Features.Set(CookieRejectedFeature.Instance);
        }

        return session;
    }

    internal static Created<SessionBody> ApiResultsCreated(SessionBody body) => ApiResults.Created(SessionLocation, body);

    private static void CountClaim(AuthMetrics metrics, IDryRunContext dryRun, string outcome)
    {
        if (!dryRun.Active)
        {
            metrics.Claim(outcome);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A claim sent a wrong setup token, from {ClientIp}")]
    private static partial void LogWrongToken(ILogger logger, string clientIp);

    [LoggerMessage(Level = LogLevel.Information, Message = "The instance was claimed by the account {AccountId}")]
    private static partial void LogClaimed(ILogger logger, Orvano.Wire.Ids.AccountId accountId);
}
