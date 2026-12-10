namespace Orvano.Infrastructure.Api.Contract;

/// <summary>
/// Marks a property that is a list of rows of text cells where any cell may be <c>null</c>
/// (<c>IReadOnlyList&lt;IReadOnlyList&lt;string?&gt;&gt;</c>): the contract types its cells as string or null, which
/// the framework cannot see in a generic argument (spec 0039).
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class NullableCellsAttribute : Attribute;
