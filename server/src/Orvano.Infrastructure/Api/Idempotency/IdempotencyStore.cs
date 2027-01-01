using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Orvano.Infrastructure.Database;

namespace Orvano.Infrastructure.Api.Idempotency;

/// <summary>What a claim found.</summary>
internal abstract record ClaimOutcome
{
    private ClaimOutcome()
    {
    }

    public sealed record Claimed(Guid Id, Guid Token) : ClaimOutcome;

    /// <summary>A stored answer. <paramref name="RetryAfter"/> is kept for a <c>202</c> that asks the caller to wait (spec 0021).</summary>
    public sealed record Replay(int Status, string? ContentType, string? Location, byte[]? Body, string? RetryAfter = null) : ClaimOutcome;

    public sealed record Unavailable : ClaimOutcome;

    public sealed record Reused : ClaimOutcome;

    public sealed record InProgress : ClaimOutcome;
}

/// <summary>
/// The statements on <c>core.idempotency_keys</c> (spec 0006, "Idempotency"). Each runs on its own pooled app login
/// connection with a 5 second timeout. Every statement filters by <c>id</c> or by (<c>scope</c>, <c>key</c>), except
/// the sweep; "now" is always a parameter, never SQL <c>now()</c>.
/// </summary>
internal sealed class IdempotencyStore(NpgsqlDataSource appLogin, DatabaseReadiness readiness)
{
    public const int CommandTimeoutSeconds = 5;
    public const int SweepBatch = 1000;
    private const int MaxRounds = 3;

    private const string Insert = """
        INSERT INTO core.idempotency_keys (id, scope, key, request_hash, state, claim_token, locked_until, body_withheld, created_at, expires_at)
        VALUES ($1, $2, $3, $4, 'started', $5, $6, false, $7, $8)
        ON CONFLICT (scope, key) DO NOTHING
        """;

    private const string Read = """
        SELECT id, request_hash, state, claim_token, locked_until, expires_at, response_status, response_headers, response_body, body_withheld
        FROM core.idempotency_keys WHERE scope = $1 AND key = $2
        """;

    private const string DeleteExpired = "DELETE FROM core.idempotency_keys WHERE id = $1 AND expires_at < $2";

    private const string TakeOver = """
        UPDATE core.idempotency_keys SET claim_token = $2, locked_until = $3
        WHERE id = $1 AND state = 'started' AND claim_token = $4 AND locked_until <= $5
        """;

    private const string Complete = """
        UPDATE core.idempotency_keys
        SET state = 'completed', response_status = $3, response_headers = $4, response_body = $5, body_withheld = $6
        WHERE id = $1 AND claim_token = $2
        """;

    private const string Extend = """
        UPDATE core.idempotency_keys SET locked_until = GREATEST(locked_until, $3)
        WHERE id = $1 AND claim_token = $2 AND state = 'started'
        """;

    private const string Release = "DELETE FROM core.idempotency_keys WHERE id = $1 AND claim_token = $2 AND state = 'started'";

    private const string Sweep = """
        DELETE FROM core.idempotency_keys
        WHERE id IN (SELECT id FROM core.idempotency_keys WHERE expires_at < $1 LIMIT 1000)
        """;

    public async Task<ClaimOutcome> ClaimAsync(byte[] scope, string key, byte[] requestHash, DateTimeOffset now, IdempotencyOptions options, CancellationToken cancellationToken)
    {
        readiness.ThrowIfNotReady();
        await using var connection = await appLogin.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var rounds = 0;
        while (true)
        {
            var id = Guid.CreateVersion7();
            var token = Guid.CreateVersion7();
            await using (var insert = Command(connection, Insert,
                Uuid(id), Bytes(scope), Text(key), Bytes(requestHash), Uuid(token), Time(now + options.ClaimLock), Time(now), Time(now + options.Retention)))
            {
                if (await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
                {
                    return new ClaimOutcome.Claimed(id, token);
                }
            }

            // Step 2: read what holds the key, and loop back to step 1 when it went away.
            while (true)
            {
                var row = await ReadAsync(connection, scope, key, cancellationToken).ConfigureAwait(false);
                if (row is null)
                {
                    break;
                }

                if (row.ExpiresAt < now)
                {
                    await using var delete = Command(connection, DeleteExpired, Uuid(row.Id), Time(now));
                    await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    break;
                }

                if (!row.RequestHash.AsSpan().SequenceEqual(requestHash))
                {
                    return new ClaimOutcome.Reused();
                }

                switch (row.State)
                {
                    case "completed":
                        return row.BodyWithheld
                            ? new ClaimOutcome.Unavailable()
                            : new ClaimOutcome.Replay(row.ResponseStatus ?? 200, row.ContentType, row.Location, row.Body, row.RetryAfter);
                    case "committed":
                        return new ClaimOutcome.Unavailable();
                    case "started" when row.LockedUntil > now:
                        return new ClaimOutcome.InProgress();
                }

                var newToken = Guid.CreateVersion7();
                await using var takeOver = Command(connection, TakeOver, Uuid(row.Id), Uuid(newToken), Time(now + options.ClaimLock), Uuid(row.ClaimToken), Time(now));
                if (await takeOver.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1)
                {
                    return new ClaimOutcome.Claimed(row.Id, newToken);
                }
            }

            if (++rounds >= MaxRounds)
            {
                return new ClaimOutcome.InProgress();
            }
        }
    }

    public async Task CompleteAsync(Guid id, Guid token, int status, string? contentType, string? location, byte[]? body, bool withheld, string? retryAfter, CancellationToken cancellationToken)
    {
        var stored = new Dictionary<string, string?> { ["content_type"] = contentType, ["location"] = location };
        if (retryAfter is not null)
        {
            stored["retry_after"] = retryAfter;
        }

        var headers = JsonSerializer.Serialize(stored);
        await using var connection = await appLogin.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, Complete,
            Uuid(id), Uuid(token), new NpgsqlParameter { Value = status, NpgsqlDbType = NpgsqlDbType.Integer },
            new NpgsqlParameter { Value = headers, NpgsqlDbType = NpgsqlDbType.Jsonb }, Bytes(withheld ? null : body),
            new NpgsqlParameter { Value = withheld, NpgsqlDbType = NpgsqlDbType.Boolean });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Moves a held claim's lock forward to <paramref name="lockedUntil"/>, never back (spec 0041: a streamed body still being read).</summary>
    public async Task ExtendAsync(Guid id, Guid token, DateTimeOffset lockedUntil, CancellationToken cancellationToken)
    {
        await using var connection = await appLogin.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, Extend, Uuid(id), Uuid(token), Time(lockedUntil));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ReleaseAsync(Guid id, Guid token, CancellationToken cancellationToken)
    {
        await using var connection = await appLogin.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = Command(connection, Release, Uuid(id), Uuid(token));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes every expired row, a thousand at a time. Returns how many went.</summary>
    public async Task<int> SweepAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await appLogin.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var total = 0;
        int deleted;
        do
        {
            await using var command = Command(connection, Sweep, Time(now));
            deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            total += deleted;
        }
        while (deleted >= SweepBatch);

        return total;
    }

    private static async Task<Row?> ReadAsync(NpgsqlConnection connection, byte[] scope, string key, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, Read, Bytes(scope), Text(key));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        string? contentType = null, location = null, retryAfter = null;
        if (!reader.IsDBNull(7))
        {
            using var headers = JsonDocument.Parse(reader.GetString(7));
            contentType = headers.RootElement.TryGetProperty("content_type", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            location = headers.RootElement.TryGetProperty("location", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
            retryAfter = headers.RootElement.TryGetProperty("retry_after", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
        }

        return new Row(
            reader.GetGuid(0),
            reader.GetFieldValue<byte[]>(1),
            reader.GetString(2),
            reader.GetGuid(3),
            reader.GetFieldValue<DateTimeOffset>(4),
            reader.GetFieldValue<DateTimeOffset>(5),
            reader.IsDBNull(6) ? null : reader.GetInt32(6),
            contentType,
            location,
            reader.IsDBNull(8) ? null : reader.GetFieldValue<byte[]>(8),
            reader.GetBoolean(9),
            retryAfter);
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, params NpgsqlParameter[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection) { CommandTimeout = CommandTimeoutSeconds };
        command.Parameters.AddRange(parameters);
        return command;
    }

    private static NpgsqlParameter Uuid(Guid value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Uuid };

    private static NpgsqlParameter Text(string value) => new() { Value = value, NpgsqlDbType = NpgsqlDbType.Text };

    private static NpgsqlParameter Bytes(byte[]? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bytea };

    private static NpgsqlParameter Time(DateTimeOffset value) => new() { Value = value.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz };

    private sealed record Row(
        Guid Id, byte[] RequestHash, string State, Guid ClaimToken, DateTimeOffset LockedUntil, DateTimeOffset ExpiresAt,
        int? ResponseStatus, string? ContentType, string? Location, byte[]? Body, bool BodyWithheld, string? RetryAfter);
}
