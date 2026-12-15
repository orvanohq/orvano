using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Api;

namespace Orvano.Infrastructure.Setup;

/// <summary>Registers the setup check (spec 0091) and its sources.</summary>
public static class SetupCheckServiceCollectionExtensions
{
    /// <summary>
    /// Registers the <c>Setup:Checks</c> settings (checked at startup), <c>setup.get_checks</c> (mapped by <c>MapV1</c>, which
    /// stops startup unless the registered sources cover the eight IDs exactly once) and the database check. Each module
    /// adds its own sources with <see cref="AddSetupCheck{T}"/>.
    /// </summary>
    public static IServiceCollection AddOrvanoSetupChecks(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<SetupCheckOptions>().BindConfiguration(SetupCheckOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<SetupCheckOptions>, SetupCheckOptionsValidator>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SetupChecks>();
        services.AddSetupCheck<DatabaseSetupCheck>();
        services.AddV1Endpoints(SetupCheckEndpoints.Map);
        return services;
    }

    /// <summary>
    /// Adds one module's setup check source: scoped, resolved in a scope of its own for each run, answering the IDs it
    /// names in <see cref="ISetupCheck.Ids"/>.
    /// </summary>
    public static IServiceCollection AddSetupCheck<T>(this IServiceCollection services)
        where T : class, ISetupCheck
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<T>();
        services.AddSingleton(new SetupCheckSource(typeof(T), T.Ids));
        return services;
    }
}

/// <summary>One registered source: its type and the IDs it answers.</summary>
internal sealed record SetupCheckSource(Type Type, IReadOnlyList<string> Ids);
