using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Orvano.Infrastructure.Executor;

/// <summary>Registers the executor client once, for every module that calls the executor (spec 0082).</summary>
public static class ExecutorClientRegistration
{
    /// <summary>
    /// Binds and validates <c>Executor:</c> and adds the typed <see cref="IExecutorClient"/>; a second call adds nothing.
    /// </summary>
    public static IServiceCollection AddOrvanoExecutorClient(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.Any(d => d.ServiceType == typeof(Marker)))
        {
            return services;
        }

        services.AddSingleton<Marker>();
        services.AddOptions<ExecutorOptions>().BindConfiguration(ExecutorOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<ExecutorOptions>, ExecutorOptionsValidator>();
        services.AddHttpClient<IExecutorClient, ExecutorClient>((provider, http) =>
                ExecutorClient.Configure(http, provider.GetRequiredService<IOptions<ExecutorOptions>>().Value))
            .ConfigurePrimaryHttpMessageHandler(ExecutorClient.Handler);
        return services;
    }

    private sealed class Marker;
}
