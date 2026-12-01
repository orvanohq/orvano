using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Events;
using Orvano.Wire.DryRun;

namespace Orvano.Infrastructure.Api.DryRun;

/// <summary>The scoped <see cref="IDryRunContext"/>. Stage 10 turns it on; the outbox writer records events into it.</summary>
public sealed class DryRunContext : IDryRunContext
{
    private readonly List<DryRunEvent> _events = [];
    private readonly List<string> _sql = [];
    private readonly List<DryRunFile> _files = [];

    /// <inheritdoc />
    public bool Active { get; private set; }

    internal IReadOnlyList<DryRunEvent> Events => _events;

    internal IReadOnlyList<string> Sql => _sql;

    internal IReadOnlyList<DryRunFile> Files => _files;

    /// <summary>Turns the dry run on for this scope.</summary>
    public void Activate() => Active = true;

    /// <inheritdoc />
    public void RecordSql(string statement)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(statement);
        _sql.Add(statement);
    }

    /// <inheritdoc />
    public void RecordFile(string path, string change)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (change is not ("create" or "update" or "delete"))
        {
            throw new ArgumentException("The change is create, update or delete.", nameof(change));
        }

        _files.Add(new DryRunFile(path, change));
    }

    internal void RecordEvent(string type, string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        _events.Add(new DryRunEvent(type, document.RootElement.Clone()));
    }
}

/// <summary>
/// The EF Core commit point: in a dry run, rolls the transaction back instead of committing it, with no error. Added to
/// every Orvano context.
/// </summary>
internal sealed class DryRunCommitInterceptor(IDryRunContext dryRun) : DbTransactionInterceptor
{
    public override InterceptionResult TransactionCommitting(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (!dryRun.Active)
        {
            return result;
        }

        transaction.Rollback();
        return InterceptionResult.Suppress();
    }

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (!dryRun.Active)
        {
            return result;
        }

        await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        return InterceptionResult.Suppress();
    }
}

/// <summary>
/// The raw Npgsql commit point. Commit every raw transaction that wrote an outbox event through it: in a dry run it
/// rolls back instead, with no error. After a real commit it pulses the scope's wake signals (spec 0008).
/// </summary>
public sealed class ChangeCommitter(IDryRunContext dryRun, CommitSignals signals)
{
    /// <summary>Commits, or rolls back during a dry run.</summary>
    public async Task CommitAsync(NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (dryRun.Active)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            signals.Clear();
            return;
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        signals.Flush();
    }
}
