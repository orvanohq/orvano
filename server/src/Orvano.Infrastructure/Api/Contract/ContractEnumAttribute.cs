namespace Orvano.Infrastructure.Api.Contract;

/// <summary>
/// Exports a request's string property with these values as its contract <c>enum</c> (spec 0094, AC-3). The server
/// still checks the value itself and answers its own field error, so the binding never refuses it first.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ContractEnumAttribute(params string[] values) : Attribute
{
    /// <summary>The values the request takes.</summary>
    public IReadOnlyList<string> Values { get; } = values;
}
