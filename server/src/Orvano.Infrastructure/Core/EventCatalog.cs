using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Wire.Events;

namespace Orvano.Infrastructure.Core;

/// <summary>A set of definitions a module registered with <c>AddEvents</c>.</summary>
internal sealed record EventRegistration(IReadOnlyList<EventDefinition> Definitions);

/// <summary>
/// Every registered event (spec 0007, "The catalogs"). Built when the host starts: a type that breaks the grammar, an
/// empty summary or description, a bad resource noun or one on a two part type (spec 0008), or two definitions with one
/// type stop startup. The outbox writer refuses a definition
/// that is not in it, so <c>events.yaml</c> is complete by construction.
/// </summary>
public sealed class EventCatalog
{
    private readonly Dictionary<string, EventDefinition> _byType = new(StringComparer.Ordinal);

    internal EventCatalog(IEnumerable<EventRegistration> registrations)
    {
        foreach (var definition in registrations.SelectMany(r => r.Definitions))
        {
            ArgumentNullException.ThrowIfNull(definition);
            if (!EventDefinition.IsValidType(definition.Type))
            {
                throw new InvalidOperationException($"The event type '{definition.Type}' breaks the grammar: 2 or 3 lowercase snake_case parts joined by dots, such as project.created.");
            }

            if (string.IsNullOrWhiteSpace(definition.Summary) || string.IsNullOrWhiteSpace(definition.Description))
            {
                throw new InvalidOperationException($"The event type '{definition.Type}' needs a summary and a description.");
            }

            if (definition.Resource is { } noun)
            {
                if (!EventDefinition.IsValidResourceNoun(noun))
                {
                    throw new InvalidOperationException($"The event type '{definition.Type}' has the resource noun '{noun}', which breaks the grammar: one or two lowercase snake_case nouns joined by a dot, such as bucket or database.table.");
                }

                if (definition.Type.Count(c => c == '.') != 2)
                {
                    throw new InvalidOperationException($"The event type '{definition.Type}' declares the resource noun '{noun}', so it needs three parts, such as db.row.created.");
                }
            }

            if (!_byType.TryAdd(definition.Type, definition))
            {
                throw new InvalidOperationException($"The event type '{definition.Type}' is registered twice.");
            }
        }

        All = [.. _byType.Values.OrderBy(d => d.Type, StringComparer.Ordinal)];
    }

    /// <summary>Every registered definition, ordered by type.</summary>
    public IReadOnlyList<EventDefinition> All { get; }

    /// <summary>Whether this exact definition instance is registered.</summary>
    public bool IsRegistered(EventDefinition definition) =>
        definition is not null && _byType.TryGetValue(definition.Type, out var found) && ReferenceEquals(found, definition);
}

/// <summary>Registers events (spec 0007).</summary>
public static class EventServiceCollectionExtensions
{
    /// <summary>Registers a module's event definitions. Startup stops on a bad or repeated type.</summary>
    public static IServiceCollection AddEvents(this IServiceCollection services, params EventDefinition[] definitions)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(new EventRegistration(definitions));
        services.AddEventCatalog();
        return services;
    }

    /// <summary>The catalog of every registered event. Safe to call twice.</summary>
    internal static IServiceCollection AddEventCatalog(this IServiceCollection services)
    {
        services.TryAddSingleton(provider => new EventCatalog(provider.GetServices<EventRegistration>()));
        return services;
    }
}
