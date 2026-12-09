namespace Orvano.Infrastructure.Api.Contract;

/// <summary>
/// Marks a wire type whose JSON is an object with any keys, such as a row of a project's table (spec 0032). The contract
/// gives it a named schema of type <c>object</c> with <c>additionalProperties: true</c> and no properties, which the SDK
/// generator turns into a map type.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class FreeFormObjectAttribute : Attribute;
