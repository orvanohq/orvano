using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orvano.Modules.Functions.Executor;

namespace Orvano.Modules.Functions;

/// <summary>The Functions module's two public entry points (spec 0053).</summary>
public static class FunctionsModule
{
    /// <summary>
    /// Registers the module: the <c>Executor</c> settings (<c>BaseUrl</c> and <c>Token</c>, checked at startup) and the
    /// executor client.
    /// </summary>
    public static IServiceCollection AddFunctionsModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<ExecutorOptions>().BindConfiguration(ExecutorOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ExecutorOptions>, ExecutorOptionsValidator>();
        services.AddHttpClient<IExecutorClient, ExecutorClient>((provider, http) =>
                ExecutorClient.Configure(http, provider.GetRequiredService<IOptions<ExecutorOptions>>().Value))
            .ConfigurePrimaryHttpMessageHandler(ExecutorClient.Handler);
        return services;
    }

    /// <summary>Maps the module's endpoints. None yet: the functions endpoints arrive with features 55 to 58.</summary>
    public static IEndpointRouteBuilder MapFunctionsEndpoints(this IEndpointRouteBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        return v1;
    }
}
