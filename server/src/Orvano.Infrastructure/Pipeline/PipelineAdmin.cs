using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Pipeline;

/// <summary>
/// Retries a dead job or replays a parked event (spec 0008, "Cleanup"). For a later operations feature; nothing maps it
/// to HTTP yet, and whatever does must filter by project.
/// </summary>
public interface IPipelineAdmin
{
    /// <summary>
    /// Puts a dead job back to <c>queued</c>, due now, with its tries reset and its error cleared. Returns
    /// <see langword="false"/> when the job is not dead, or when a live job already holds its dedupe key.
    /// </summary>
    Task<bool> RetryDeadJobAsync(JobId id, CancellationToken cancellationToken);

    /// <summary>
    /// Runs the consumer's handler for a parked event and deletes the parked row, in one transaction. Returns
    /// <see langword="false"/> when there is no such row; lets the handler's exception through when it fails again.
    /// </summary>
    Task<bool> ReplayDeadEventAsync(string consumer, EventId id, CancellationToken cancellationToken);
}

internal sealed class PipelineAdmin(NpgsqlDataSource database, ConsumerRegistry consumers, IServiceScopeFactory scopes, TimeProvider time) : IPipelineAdmin
{
    private const string Retry = """
        UPDATE core.jobs SET state = 'queued', attempts = 0, run_at = $2, dead_at = NULL, last_error = NULL
        WHERE id = $1 AND state = 'dead'
        """;

    private const string ReadParked = """
        SELECT position, event_id, type, resource, organization_id, project_id, actor_type, actor_id, payload::text, occurred_at, recorded_at, call_run_id, call_depth
        FROM core.dead_events WHERE consumer = $1 AND event_id = $2 FOR UPDATE
        """;

    private const string DeleteParked = "DELETE FROM core.dead_events WHERE consumer = $1 AND event_id = $2";

    public async Task<bool> RetryDeadJobAsync(JobId id, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(Retry, connection);
        command.Parameters.Add(WriterGuard.Uuid(id.Value));
        command.Parameters.Add(WriterGuard.Time(time.GetUtcNow()));
        try
        {
            return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
        }
        catch (PostgresException exception) when (exception is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_jobs_dedupe_key" })
        {
            return false;
        }
    }

    public async Task<bool> ReplayDeadEventAsync(string consumer, EventId id, CancellationToken cancellationToken)
    {
        if (!consumers.TryGet(consumer, out var info))
        {
            throw new ArgumentException($"No event consumer is registered with the name '{consumer}'.", nameof(consumer));
        }

        await using var connection = await database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        RecordedEvent parked;
        await using (var read = new NpgsqlCommand(ReadParked, connection, transaction))
        {
            read.Parameters.Add(WriterGuard.Text(consumer));
            read.Parameters.Add(WriterGuard.Uuid(id.Value));
            await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            parked = EventRows.Map(reader, 0);
        }

        var scope = scopes.CreateAsyncScope();
        await using (scope.ConfigureAwait(false))
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
            var handler = (IEventConsumer)scope.ServiceProvider.GetRequiredService(info.ConsumerType);
            var context = new EventConsumerContext(connection, transaction);
            await handler.HandleAsync([parked], context, cancellationToken).ConfigureAwait(false);

            await using (var delete = new NpgsqlCommand(DeleteParked, connection, transaction))
            {
                delete.Parameters.Add(WriterGuard.Text(consumer));
                delete.Parameters.Add(WriterGuard.Uuid(id.Value));
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            scope.ServiceProvider.GetRequiredService<CommitSignals>().Flush();
            context.Committed();
        }

        return true;
    }
}
