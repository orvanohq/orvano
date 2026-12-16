using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Versions;

namespace Orvano.Infrastructure.Updates;

/// <summary>Registers the update check (spec 0095, AC-1 to AC-3).</summary>
public static class UpdateServiceCollectionExtensions
{
    /// <summary>
    /// Registers the <c>Updates:</c> settings (checked at startup), the checker with its own <c>HttpClient</c> (no
    /// redirect, no proxy headers of ours, no trace headers, a 10 second timeout), its schedule and
    /// <c>update.get_status</c>.
    /// </summary>
    public static IServiceCollection AddOrvanoUpdates(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddOptions<UpdatesOptions>().BindConfiguration(UpdatesOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<UpdatesOptions>, UpdatesOptionsValidator>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new UpdateCurrentVersion(OrvanoVersion.Current));
        services.TryAddSingleton<UpdateChecker>();
        services.AddHttpClient(UpdateChecker.ClientName, http => http.Timeout = UpdateChecker.RequestTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ActivityHeadersPropagator = null,
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.None,
            })
            .RemoveAllLoggers();
        services.AddHostedService<UpdateCheckSchedule>();
        services.AddV1Endpoints(UpdateEndpoints.Map);
        return services;
    }
}
