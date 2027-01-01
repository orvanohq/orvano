using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Events;

/// <summary>
/// Follows the event log with its own bookmark (spec 0008, "Consumers"). Register it with <c>AddEventConsumer</c>.
/// Every event of its types arrives in position order, at least once, so make the handler safe to repeat. The handler
/// uses only the given connection and transaction, with plain Npgsql; does database work only (usually
/// <c>IJobQueue.EnqueueAsync</c>); and never calls outside the process. Its work commits with the bookmark.
/// </summary>
public interface IEventConsumer
{
    /// <summary>A stable name matching <c>^[a-z][a-z0-9_]{0,62}$</c>, such as <c>webhooks</c>.</summary>
    string Name { get; }

    /// <summary>The event types it receives, or <see langword="null"/> for every type.</summary>
    IReadOnlyCollection<EventDefinition>? Types { get; }

    /// <summary>Handles events in position order. Throw to roll its work back; the same events come again.</summary>
    Task HandleAsync(IReadOnlyList<RecordedEvent> events, EventConsumerContext context, CancellationToken cancellationToken);
}

/// <summary>The transaction a consumer handler works in.</summary>
public sealed class EventConsumerContext
{
    internal EventConsumerContext(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        Connection = connection;
        Transaction = transaction;
    }

    /// <summary>The connection, logged in as the app login.</summary>
    public NpgsqlConnection Connection { get; }

    /// <summary>The open transaction that also moves the bookmark. Pass it to every command.</summary>
    public NpgsqlTransaction Transaction { get; }

    private List<Action>? _afterCommit;

    /// <summary>
    /// Runs <paramref name="action"/> once this batch's transaction has committed, and never when it rolls back, so a
    /// batch handled again does not repeat it (spec 0084, AC-2: a run is counted only once its row is stored). The action
    /// must not throw or wait.
    /// </summary>
    public void AfterCommit(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        (_afterCommit ??= []).Add(action);
    }

    /// <summary>Runs the <see cref="AfterCommit"/> actions; the dispatcher calls it right after the commit.</summary>
    internal void Committed()
    {
        if (_afterCommit is null)
        {
            return;
        }

        foreach (var action in _afterCommit)
        {
            action();
        }

        _afterCommit = null;
    }

    /// <summary>
    /// Sets <c>orvano.project_id</c> for the statements that follow, so the handler can read and write its module's
    /// walled tables one project at a time.
    /// </summary>
    public async Task UseProjectAsync(ProjectId projectId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT set_config('orvano.project_id', $1, true)", Connection, Transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = projectId.Value.ToString(), NpgsqlDbType = NpgsqlDbType.Text });
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>A consumer type registered with <c>AddEventConsumer</c>.</summary>
internal sealed record EventConsumerRegistration(Type ConsumerType);

/// <summary>One registered consumer: its name and type filter, read once at startup.</summary>
internal sealed record ConsumerInfo(string Name, Type ConsumerType, string[]? Types);

/// <summary>Every registered consumer (singleton). A bad or repeated name stops startup.</summary>
internal sealed partial class ConsumerRegistry
{
    private readonly Dictionary<string, ConsumerInfo> _byName = new(StringComparer.Ordinal);

    public ConsumerRegistry(IEnumerable<EventConsumerRegistration> registrations, IServiceScopeFactory scopes)
    {
        using var scope = scopes.CreateScope();
        foreach (var registration in registrations)
        {
            var consumer = (IEventConsumer)scope.ServiceProvider.GetRequiredService(registration.ConsumerType);
            if (!IsValidName(consumer.Name))
            {
                throw new InvalidOperationException($"The event consumer name '{consumer.Name}' breaks the grammar: a lowercase letter, then up to 62 lowercase letters, digits or underscores.");
            }

            var types = consumer.Types?.Select(t => t.Type).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (!_byName.TryAdd(consumer.Name, new ConsumerInfo(consumer.Name, registration.ConsumerType, types)))
            {
                throw new InvalidOperationException($"The event consumer name '{consumer.Name}' is registered twice.");
            }
        }

        All = [.. _byName.Values.OrderBy(c => c.Name, StringComparer.Ordinal)];
        Names = [.. All.Select(c => c.Name)];
    }

    public IReadOnlyList<ConsumerInfo> All { get; }

    public IReadOnlyList<string> Names { get; }

    public bool TryGet(string name, out ConsumerInfo info) => _byName.TryGetValue(name, out info!);

    public static bool IsValidName(string? name) => name is not null && NameGrammar().IsMatch(name);

    [GeneratedRegex("^[a-z][a-z0-9_]{0,62}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NameGrammar();
}
