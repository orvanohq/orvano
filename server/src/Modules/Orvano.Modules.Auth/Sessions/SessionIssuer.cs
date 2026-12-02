using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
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

/// <summary>
/// The pieces every flow that changes sessions shares, all inside the caller's <see cref="AuthDbContext"/> transaction:
/// starting a session under the per account cap, ending sessions, the cookie after a real commit, and the helpers to
/// reach the transaction's raw connection for the outbox and audit writers.
/// </summary>
internal sealed class SessionIssuer(AuthDbContext db, IOptions<AuthOptions> options, IOutboxWriter outbox, IAuditWriter audit, TenantContextHolder tenant)
{
    public AuthDbContext Db => db;

    public AuthOptions Settings => options.Value;

    /// <summary>Starts a session for the account, ending its oldest sessions first when it holds the cap already.</summary>
    public async Task<StartedSession> StartAsync(AccountId accountId, DateTimeOffset now, HttpContext http, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        var settings = options.Value.Sessions;
        var held = await db.Sessions.CountAsync(s => s.AccountId == accountId, cancellationToken).ConfigureAwait(false);
        var evicted = 0;
        if (held >= settings.MaxPerAccount)
        {
            var oldest = await db.Sessions.Where(s => s.AccountId == accountId)
                .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id)
                .Take(held - settings.MaxPerAccount + 1)
                .Select(s => s.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            evicted = await db.Sessions.Where(s => oldest.Contains(s.Id)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }

        var token = SessionTokens.Create();
        var session = AccountSession.Start(accountId, token.Hash, now, settings.Lifetime, tenant.ClientIp, http.Request.Headers.UserAgent.ToString() is { Length: > 0 } agent ? agent : null);
        db.Sessions.Add(session);
        return new StartedSession(session, token, evicted);
    }

    /// <summary>Ends one session by its ID. Returns how many rows went (0 or 1).</summary>
    public Task<int> EndAsync(AccountSessionId sessionId, CancellationToken cancellationToken) =>
        db.Sessions.Where(s => s.Id == sessionId).ExecuteDeleteAsync(cancellationToken);

    /// <summary>Ends every session of the account.</summary>
    public Task<int> EndAllAsync(AccountId accountId, CancellationToken cancellationToken) =>
        db.Sessions.Where(s => s.AccountId == accountId).ExecuteDeleteAsync(cancellationToken);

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
    public static JsonElement NameDiff(string before, string after)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("before");
            writer.WriteString("name", before);
            writer.WriteEndObject();
            writer.WriteStartObject("after");
            writer.WriteString("name", after);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.ToArray());
        return document.RootElement.Clone();
    }
}
