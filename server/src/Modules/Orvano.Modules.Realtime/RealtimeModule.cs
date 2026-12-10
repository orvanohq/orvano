using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Modules.Realtime.Connect;
using Orvano.Modules.Realtime.Connections;
using Orvano.Modules.Realtime.Dispatch;
using Orvano.Wire.Api;
using Orvano.Wire.Realtime;

namespace Orvano.Modules.Realtime;

/// <summary>The Realtime module's two public entry points (spec 0042).</summary>
public static class RealtimeModule
{
    /// <summary>
    /// Registers the module: the <c>Realtime</c> settings (checked at startup), the connection registry, the dispatcher
    /// (a hosted service that follows the event log), the <c>realtime.*</c> errors and the <c>Orvano.Realtime</c> meter.
    /// It reads the credential checks other modules register (<c>ICredentialCheck</c>) and <c>ISchemaOverview</c>, so
    /// call it after the Auth, Projects, Database and Ai modules. The Host also calls <c>UseWebSockets</c> before the
    /// <c>/v1</c> pipeline.
    /// </summary>
    public static IServiceCollection AddRealtimeModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<RealtimeOptions>().BindConfiguration(RealtimeOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<RealtimeOptions>, RealtimeOptionsValidator>();
        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<RealtimeMetrics>();
        services.AddSingleton<ConnectionRegistry>();
        services.AddSingleton<ConnectionServices>();
        services.AddSingleton<RealtimeDispatcher>();
        services.AddHostedService<RealtimeDispatcherService>();
        services.AddErrors([.. RealtimeErrors.All]);
        return services;
    }

    /// <summary>Maps <c>GET /v1/realtime</c> (<c>realtime.connect</c>, tagged <c>client</c>, anonymous: the socket signs in with its first message).</summary>
    public static RouteGroupBuilder MapRealtimeEndpoints(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        v1.MapGet("/realtime", ConnectEndpoint.ConnectAsync)
            .WithName(RealtimeProtocol.ConnectOperation)
            .WithSummary("Open a realtime connection")
            .WithDescription("Upgrades to a WebSocket with the subprotocol orvano.v1 for the project in the project query parameter. The client signs in with its first message (auth) and then subscribes to channels; contract/realtime.yaml describes every message. Send no credential on the upgrade itself: it is never read.")
            .WithSurface(ApiSurface.Client)
            .AllowAnonymous()
            .WebSocket()
            .Produces(StatusCodes.Status101SwitchingProtocols)
            .WithErrors(RealtimeErrors.UpgradeRequired, RealtimeErrors.ProtocolUnsupported, RealtimeErrors.ConnectionLimit, Orvano.Infrastructure.Api.Access.ProjectErrors.ProjectNotFound);
        return v1;
    }
}
