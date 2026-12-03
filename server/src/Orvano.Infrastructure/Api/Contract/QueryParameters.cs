using Microsoft.AspNetCore.Builder;

namespace Orvano.Infrastructure.Api.Contract;

/// <summary>One query parameter as the contract describes it.</summary>
/// <param name="Name">The parameter's name, such as <c>project_id</c>.</param>
/// <param name="Description">One sentence for the contract.</param>
/// <param name="Pattern">A regular expression the value matches, or <see langword="null"/>.</param>
/// <param name="Format">A JSON Schema format, such as <c>date-time</c>, or <see langword="null"/>.</param>
/// <param name="MaxLength">The longest value, or <see langword="null"/>.</param>
/// <param name="Values">The only values allowed, or <see langword="null"/>.</param>
internal sealed record QueryParameter(string Name, string Description, string? Pattern = null, string? Format = null, int? MaxLength = null, IReadOnlyList<string>? Values = null);

/// <summary>
/// Endpoint metadata: the handler parameter of type <see cref="BoundBy"/> binds itself from these query parameters, so
/// the contract lists them in its place (spec 0014, the audit filters).
/// </summary>
internal sealed record QueryParametersMetadata(Type BoundBy, IReadOnlyList<QueryParameter> Parameters);

internal static class QueryParametersExtensions
{
    /// <summary>Describes the query parameters a self binding handler parameter of type <typeparamref name="T"/> reads.</summary>
    public static TBuilder WithQueryParameters<T, TBuilder>(this TBuilder builder, IReadOnlyList<QueryParameter> parameters)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(new QueryParametersMetadata(typeof(T), parameters));
        return builder;
    }
}
