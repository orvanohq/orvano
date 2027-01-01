using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Auth.CliLogins;

/// <summary>A live CLI login, as the token lookup found it (spec 0031).</summary>
internal sealed record CliSession(
    AccountSessionId SessionId,
    AccountId AccountId,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset ExpiresAt,
    string Email,
    string Name,
    DateTimeOffset AccountCreatedAt,
    string? PendingRole,
    string ClientName);

/// <summary>
/// The caller of a request identified by a CLI login token (spec 0031, "Request pipeline"). Its presence on
/// <see cref="HttpContext.Features"/> is what makes a caller a CLI login caller: <c>Authorize</c> limits it to
/// <c>management</c> endpoints and skips the CSRF and <c>Origin</c> checks.
/// </summary>
internal sealed record CliCaller(CliSession Session);

/// <summary>Finds and touches CLI logins: rows of <c>auth.account_sessions</c> of kind <c>cli</c>.</summary>
internal sealed class CliSessionLookup(NpgsqlDataSource database, IOptions<AuthOptions> options)
{
    private const string Lookup = """
        SELECT s.id, s.account_id, s.created_at, s.last_seen_at, s.expires_at, a.email, a.name, a.created_at, a.pending_role, s.client_name
        FROM auth.account_sessions s JOIN auth.accounts a ON a.id = s.account_id
        WHERE s.token_hash = $1 AND s.kind = 'cli'
        """;

    /// <summary>The CLI login for a token, or <see langword="null"/> when none matches or it is past its lifetime or idle timeout.</summary>
    public async Task<CliSession?> FindValidAsync(CliToken token, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(token);
        await using var command = database.CreateCommand(Lookup);
        command.Parameters.Add(new NpgsqlParameter { Value = token.Hash, NpgsqlDbType = NpgsqlDbType.Bytea });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var session = new CliSession(
            AccountSessionId.From(reader.GetGuid(0)),
            AccountId.From(reader.GetGuid(1)),
            reader.GetFieldValue<DateTimeOffset>(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetFieldValue<DateTimeOffset>(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetFieldValue<DateTimeOffset>(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? "" : reader.GetString(9));
        return session.ExpiresAt <= now || session.LastSeenAt + options.Value.CliSessions.IdleTimeout <= now ? null : session;
    }

    /// <summary>Writes <c>last_seen_at</c> when it is older than 5 minutes: the session touch exception, no event.</summary>
    public async Task TouchIfStaleAsync(CliSession session, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (now - session.LastSeenAt < Sessions.SessionTokens.TouchEvery)
        {
            return;
        }

        await using var command = database.CreateCommand("UPDATE auth.account_sessions SET last_seen_at = $2 WHERE id = $1 AND last_seen_at < $2");
        command.Parameters.Add(new NpgsqlParameter { Value = session.SessionId.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = now.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The console's miss counter (spec 0031, AC-2): an account may look up 10 unknown or expired codes per 15 minutes;
/// past that every lookup answers <c>auth.cli_login_throttled</c> until the window ends. In memory, keyed by account ID,
/// lost on restart; a hit does not reset it.
/// </summary>
internal sealed class CliLoginThrottle(TimeProvider time)
{
    public const int MaxMisses = 10;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private const int PruneAbove = 10_000;

    private readonly ConcurrentDictionary<AccountId, Counter> _counters = new();

    /// <summary>How long the account must wait, or <see langword="null"/> when it may look up a code now.</summary>
    public TimeSpan? RetryAfter(AccountId accountId)
    {
        var now = time.GetUtcNow();
        return _counters.TryGetValue(accountId, out var counter) && counter.Start + Window > now && counter.Count >= MaxMisses
            ? counter.Start + Window - now
            : null;
    }

    /// <summary>Counts one unknown or expired code.</summary>
    public void Missed(AccountId accountId)
    {
        var now = time.GetUtcNow();
        _counters.AddOrUpdate(accountId, _ => new Counter(now, 1), (_, old) => old.Start + Window > now ? old with { Count = old.Count + 1 } : new Counter(now, 1));
        if (_counters.Count > PruneAbove)
        {
            foreach (var (key, counter) in _counters)
            {
                if (counter.Start + Window <= now)
                {
                    // Only the count read above: another request may have started a new one since.
                    _counters.TryRemove(new KeyValuePair<AccountId, Counter>(key, counter));
                }
            }
        }
    }

    private sealed record Counter(DateTimeOffset Start, int Count);
}
