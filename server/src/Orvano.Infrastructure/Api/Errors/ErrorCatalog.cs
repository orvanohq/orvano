using Orvano.Wire.Errors;

namespace Orvano.Infrastructure.Api.Errors;

/// <summary>A set of definitions a module registered with <c>AddErrors</c>.</summary>
internal sealed record ErrorRegistration(IReadOnlyList<ErrorDefinition> Definitions);

/// <summary>
/// Every registered error code. Built when the host starts: a code that breaks the grammar, an empty title, description
/// or hint, or two definitions with one code, stop startup. The contract writes <c>errors.yaml</c> from <see cref="All"/>.
/// </summary>
public sealed class ErrorCatalog
{
    private readonly Dictionary<string, ErrorDefinition> _byCode = new(StringComparer.Ordinal);

    internal ErrorCatalog(IEnumerable<ErrorRegistration> registrations)
    {
        foreach (var definition in registrations.SelectMany(r => r.Definitions))
        {
            ArgumentNullException.ThrowIfNull(definition);
            if (!ErrorDefinition.IsValidCode(definition.Code))
            {
                throw new InvalidOperationException($"The error code '{definition.Code}' breaks the grammar <area>.<reason>, both parts lowercase snake_case.");
            }

            if (string.IsNullOrWhiteSpace(definition.DefaultHint) || string.IsNullOrWhiteSpace(definition.Title))
            {
                throw new InvalidOperationException($"The error code '{definition.Code}' needs a title and a default hint.");
            }

            if (string.IsNullOrWhiteSpace(definition.Description))
            {
                throw new InvalidOperationException($"The error code '{definition.Code}' needs a description.");
            }

            if (definition.Status is < 400 or > 599)
            {
                throw new InvalidOperationException($"The error code '{definition.Code}' needs a 4xx or 5xx status.");
            }

            if (!_byCode.TryAdd(definition.Code, definition))
            {
                throw new InvalidOperationException($"The error code '{definition.Code}' is registered twice.");
            }
        }

        All = [.. _byCode.Values.OrderBy(d => d.Code, StringComparer.Ordinal)];
    }

    /// <summary>Every registered definition, ordered by code.</summary>
    public IReadOnlyList<ErrorDefinition> All { get; }

    /// <summary>The definition registered under <paramref name="code"/>, or null (spec 0067, <c>log.explain</c>).</summary>
    public ErrorDefinition? Find(string? code) => code is not null && _byCode.TryGetValue(code, out var found) ? found : null;

    /// <summary>Whether this exact definition is registered under its code.</summary>
    public bool IsRegistered(ErrorDefinition definition) =>
        definition is not null && _byCode.TryGetValue(definition.Code, out var found) && found == definition;
}
