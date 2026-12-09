using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.OpenApi;
using Orvano.Infrastructure.Core;

namespace Orvano.Infrastructure.Api.Contract;

/// <summary>Registers the contract builder of spec 0007.</summary>
public static class ContractServiceCollectionExtensions
{
    /// <summary>
    /// Registers the OpenAPI document <see cref="ContractDocument.Name"/> (every <c>/v1</c> endpoint and nothing else,
    /// with Orvano's document, operation and schema rules), the event catalog, the builder of the three contract
    /// documents, their cache for the <c>/v1/contract</c> endpoints, and the exporter. Called by <c>AddOrvanoApi</c>.
    /// </summary>
    public static IServiceCollection AddOrvanoContract(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var names = new SchemaNames();
        services.AddSingleton(names);
        services.AddOpenApi(ContractDocument.Name, options =>
        {
            options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;
            options.ShouldInclude = description =>
                description.RelativePath is { } path
                && (path.Equals(ContractDocument.Name, StringComparison.Ordinal) || path.StartsWith(ContractDocument.Name + "/", StringComparison.Ordinal));
            options.CreateSchemaReferenceId = names.Create;
            options.AddDocumentTransformer<ContractDocumentTransformer>();
            options.AddOperationTransformer<ContractOperationTransformer>();
            options.AddSchemaTransformer<ContractSchemaTransformer>();
        });

        services.AddEventCatalog();
        services.TryAddSingleton<ContractBuilder>();
        services.TryAddSingleton<ContractCache>();
        services.TryAddSingleton<IContractDocument, ContractDocumentReader>();
        services.TryAddSingleton<ContractExporter>();
        return services;
    }
}
