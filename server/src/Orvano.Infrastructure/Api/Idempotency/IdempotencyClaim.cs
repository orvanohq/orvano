using Npgsql;
using NpgsqlTypes;

namespace Orvano.Infrastructure.Api.Idempotency;

/// <summary>
/// The idempotency key this request claimed, if any (scoped). The outbox writer marks it <c>committed</c> inside the
/// change's transaction; a handler that changes state without an outbox event calls <see cref="MarkCommittedAsync"/>.
/// </summary>
public sealed class IdempotencyClaim
{
    private const string Mark = """
        UPDATE core.idempotency_keys SET state = 'committed'
        WHERE id = $1 AND claim_token = $2 AND state IN ('started', 'committed')
        """;

    private NpgsqlTransaction? _marked;

    /// <summary>Whether this request holds a claim.</summary>
    public bool IsActive => Id is not null;

    internal Guid? Id { get; private set; }

    internal Guid? Token { get; private set; }

    internal void Set(Guid id, Guid token)
    {
        Id = id;
        Token = token;
    }

    /// <summary>
    /// Marks the key <c>committed</c> on the caller's connection and transaction, once per transaction. Does nothing
    /// without a claim. Throws <see cref="IdempotencyClaimLostException"/> when another request took the claim over,
    /// which fails the transaction.
    /// </summary>
    public async Task MarkCommittedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        if (Id is not { } id || Token is not { } token || ReferenceEquals(_marked, transaction))
        {
            return;
        }

        await using var command = new NpgsqlCommand(Mark, connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = id, NpgsqlDbType = NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter { Value = token, NpgsqlDbType = NpgsqlDbType.Uuid });
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
        {
            throw new IdempotencyClaimLostException();
        }

        _marked = transaction;
    }
}

/// <summary>Another request took this request's idempotency claim over, so its change may not commit.</summary>
public sealed class IdempotencyClaimLostException : Exception
{
    public IdempotencyClaimLostException()
        : base("Another request took over this request's idempotency key, so its change cannot commit.")
    {
    }

    public IdempotencyClaimLostException(string message)
        : base(message)
    {
    }

    public IdempotencyClaimLostException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>A test seam just before the finish statement: throw to make it fail, return false to skip it.</summary>
internal interface IIdempotencyFaults
{
    ValueTask<bool> BeforeFinishAsync(bool succeeded);
}

internal sealed class NoIdempotencyFaults : IIdempotencyFaults
{
    public ValueTask<bool> BeforeFinishAsync(bool succeeded) => ValueTask.FromResult(true);
}
