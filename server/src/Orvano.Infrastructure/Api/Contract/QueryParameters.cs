using Microsoft.AspNetCore.Builder;

namespace Orvano.Infrastructure.Api.Contract;

/// <summary>One query parameter as the contract describes it.</summary>
/// <param name="Name">The parameter's name, such as <c>project_id</c>.</param>
/// <param name="Description">One sentence for the contract.</param>
/// <param name="Pattern">A regular expression the value matches, or <see langword="null"/>.</param>
/// <param name="Format">A JSON Schema format, such as <c>date-time</c>, or <see langword="null"/>.</param>
/// <param name="MaxLength">The longest value, or <see langword="null"/>.</param>
/// <param name="Values">The only values allowed, or <see langword="null"/>.</param>
/// <param name="Minimum">For a whole number parameter, its least value; with <paramref name="Maximum"/> the contract types it <c>integer</c>.</param>
/// <param name="Maximum">For a whole number parameter, its greatest value.</param>
/// <param name="Required">Whether every call must send it (spec 0084, <c>project_ids</c>).</param>
public sealed record QueryParameter(string Name, string Description, string? Pattern = null, string? Format = null, int? MaxLength = null, IReadOnlyList<string>? Values = null,
    int? Minimum = null, int? Maximum = null, bool Required = false);

/// <summary>
/// Endpoint metadata: the handler parameter of type <see cref="BoundBy"/> binds itself from these query parameters, so
/// the contract lists them in its place (spec 0014, the audit filters).
/// </summary>
public sealed record QueryParametersMetadata(Type BoundBy, IReadOnlyList<QueryParameter> Parameters);

/// <summary>The contract description of query parameters a handler reads itself.</summary>
public static class QueryParametersExtensions
{
    /// <summary>Describes the query parameters a self binding handler parameter of type <typeparamref name="T"/> reads.</summary>
    public static TBuilder WithQueryParameters<T, TBuilder>(this TBuilder builder, IReadOnlyList<QueryParameter> parameters)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(new QueryParametersMetadata(typeof(T), parameters));
        return builder;
    }
}
