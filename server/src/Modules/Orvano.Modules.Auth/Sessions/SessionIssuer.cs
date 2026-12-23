using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Audit;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Auth.Domain;
using Orvano.Modules.Auth.Persistence;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.Sessions;

/// <summary>A session started inside the caller's transaction, not yet committed.</summary>
internal sealed record StartedSession(AccountSession Session, NewSessionToken Token, int CapEvicted);

/// <summary>A CLI login started inside the caller's transaction, not yet committed, and the client names the cap ended.</summary>
internal sealed record StartedCliSession(AccountSession Session, CliLogins.CliToken Token, IReadOnlyList<string> Ended);

/// <summary>
/// The pieces every flow that changes sessions shares, all inside the caller's <see cref="AuthDbContext"/> transaction:
/// starting a session under the per account cap, ending sessions, the cookie after a real commit, and the helpers to
/// reach the transaction's raw connection for the outbox and audit writers.
/// </summary>
internal sealed class SessionIssuer(
    AuthDbContext db,
    IOptions<AuthOptions> options,
    IOutboxWriter outbox,
    IAuditWriter audit,
    TenantContextHolder tenant,
    [FromKeyedServices(RejectionLimiter.Cookies)] RejectionLimiter cookies,
    [FromKeyedServices(RejectionLimiter.CliTokens)] RejectionLimiter cliTokens)
{
    public AuthDbContext Db => db;

    public AuthOptions Settings => options.Value;

    /// <summary>
    /// Starts a console session for the account, ending its oldest console sessions first when it holds the cap already.
    /// The cap counts console sessions only; it never ends a CLI login (spec 0031).
    /// </summary>
    public async Task<StartedSession> StartAsync(AccountId accountId, DateTimeOffset now, HttpContext http, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        var settings = options.Value.Sessions;
        var held = await db.Sessions.CountAsync(s => s.AccountId == accountId && s.Kind == AccountSessionKinds.Console, cancellationToken).ConfigureAwait(false);
        var evicted = 0;
        if (held >= settings.MaxPerAccount)
        {
            var oldest = await db.Sessions.Where(s => s.AccountId == accountId && s.Kind == AccountSessionKinds.Console)
                .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id)
                .Take(held - settings.MaxPerAccount + 1)
                .Select(s => s.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            evicted = await db.Sessions.Where(s => oldest.Contains(s.Id)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }

        var token = SessionTokens.Create();
        var session = AccountSession.Start(accountId, token.Hash, now, settings.Lifetime, tenant.ClientIp, http.Request.Headers.UserAgent.ToString() is { Length: > 0 } agent ? agent : null);
        db.Sessions.Add(session);
        cookies.Remember(System.Text.Encoding.UTF8.GetBytes(token.Text));
        return new StartedSession(session, token, evicted);
    }

    /// <summary>
    /// Starts a CLI login (spec 0031) for the account, ending its least recently used CLI logins first when it holds
    /// <c>Auth:CliSessions:MaxPerAccount</c> already. Never ends a console session. Call it under the account's row lock,
    /// so two exchanges for one account cannot both pass the cap.
    /// </summary>
    public async Task<StartedCliSession> StartCliAsync(AccountId accountId, string clientName, DateTimeOffset now, HttpContext http, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        var settings = options.Value.CliSessions;
        var held = await db.Sessions.CountAsync(s => s.AccountId == accountId && s.Kind == AccountSessionKinds.Cli, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string> ended = [];
        if (held >= settings.MaxPerAccount)
        {
            var least = await db.Sessions.Where(s => s.AccountId == accountId && s.Kind == AccountSessionKinds.Cli)
                .OrderBy(s => s.LastSeenAt).ThenBy(s => s.CreatedAt).ThenBy(s => s.Id)
                .Take(held - settings.MaxPerAccount + 1)
                .Select(s => new { s.Id, s.ClientName })
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var ids = least.Select(s => s.Id).ToList();
            await db.Sessions.Where(s => ids.Contains(s.Id)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            ended = [.. least.Select(s => s.ClientName ?? "")];
        }

        var token = CliLogins.CliToken.Generate();
        var session = AccountSession.StartCli(accountId, token.Hash, now, settings.Lifetime, CliLogins.CliLoginCodes.Stored(tenant.ClientIp),
            http.Request.Headers.UserAgent.ToString() is { Length: > 0 } agent ? agent : null, clientName);
        db.Sessions.Add(session);
        cliTokens.Remember(token.Hash);
        return new StartedCliSession(session, token, ended);
    }

    /// <summary>Ends one session by its ID. Returns how many rows went (0 or 1).</summary>
    public Task<int> EndAsync(AccountSessionId sessionId, CancellationToken cancellationToken) =>
        db.Sessions.Where(s => s.Id == sessionId).ExecuteDeleteAsync(cancellationToken);

    /// <summary>
    /// Ends every session of the account, CLI logins included, after deleting its CLI sign in requests (spec 0031, AC-5):
    /// the requests first, so an exchange holding one is waited for and its new CLI login is then ended too.
    /// </summary>
    public async Task<int> EndAllAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        await db.CliLogins.Where(c => c.AccountId == accountId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        return await db.Sessions.Where(s => s.AccountId == accountId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sets the caller to the account, for the claim and sign in, whose caller <c>Identify</c> left unset.</summary>
    public void SetCaller(Account account, OrganizationId? organizationId)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (!tenant.IsSet)
        {
            tenant.Set(new Actor(ActorType.Account, account.Id.Value, account.Name), organizationId);
        }
    }

    public Task WriteEventAsync<T>(IDbContextTransaction transaction, EventDefinition<T> definition, T payload, DateTimeOffset now, CancellationToken cancellationToken) =>
        outbox.WriteAsync(Connection, Raw(transaction), definition, tenant.IsSet ? tenant.OrganizationId : null, null, null, payload, now, cancellationToken);

    public Task WriteAuditAsync(IDbContextTransaction transaction, string action, AccountId target, JsonElement? diff, DateTimeOffset now, CancellationToken cancellationToken) =>
        audit.WriteAsync(Connection, Raw(transaction), new AuditEntry(action, "account", target.ToString(), diff, tenant.IsSet ? tenant.OrganizationId : null, null, now), cancellationToken);

    /// <summary>The session body for a session just started.</summary>
    public SessionBody BodyFor(StartedSession started, Account account, AccountMembership? membership, bool dryRun) =>
        SessionBody.From(started.Session.Id, started.Session.CreatedAt, started.Session.LastSeenAt, started.Session.ExpiresAt,
            options.Value.Sessions.IdleTimeout, SessionAccount.From(account), membership, account.PendingRole, dryRun ? null : started.Token.CsrfToken);

    public static NpgsqlTransaction Raw(IDbContextTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return (NpgsqlTransaction)transaction.GetDbTransaction();
    }

    private NpgsqlConnection Connection => (NpgsqlConnection)db.Database.GetDbConnection();

    /// <summary><c>{"before": {"name": ...}, "after": {"name": ...}}</c>.</summary>
    public static JsonElement NameDiff(string before, string after) => AuditDiff.Of([("name", before)], [("name", after)]);
}
