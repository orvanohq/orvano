using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Realtime.Connect;
using Orvano.Modules.Realtime.Connections;
using Orvano.Modules.Realtime.Dispatch;
using Orvano.Modules.Realtime.Persistence;
using Orvano.Modules.Realtime.RoomRules;
using Orvano.Wire.Api;
using Orvano.Wire.Events;
using Orvano.Wire.Realtime;

namespace Orvano.Modules.Realtime;

/// <summary>The Realtime module's two public entry points (spec 0042).</summary>
public static class RealtimeModule
{
    /// <summary>
    /// Registers the module: the <c>Realtime</c> settings (checked at startup), its DbContext on the <c>realtime</c>
    /// schema (room rules, spec 0044), the connection registry, the dispatcher (a hosted service that follows the event
    /// log), the room rule events, the <c>realtime_projects</c> consumer and its forget job, the <c>realtime.*</c> errors
    /// and the <c>Orvano.Realtime</c> meter.
    /// It reads the credential checks other modules register (<c>ICredentialCheck</c>) and <c>ISchemaOverview</c>, so
    /// call it after the Auth, Projects, Database and Ai modules. The Host also calls <c>UseWebSockets</c> before the
    /// <c>/v1</c> pipeline.
    /// </summary>
    public static IServiceCollection AddRealtimeModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<RealtimeOptions>().BindConfiguration(RealtimeOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<RealtimeOptions>, RealtimeOptionsValidator>();
        services.AddOrvanoDbContext<RealtimeDbContext>(RealtimeDbContext.Schema);
        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<RealtimeMetrics>();
        services.AddSingleton<RoomRuleStore>();
        services.AddSingleton<ConnectionRegistry>();
        services.AddSingleton<EventDelivery>();
        services.AddSingleton<Resume.ResumeGate>();
        services.AddSingleton<Inspector.InspectorGate>();
        services.AddSingleton<Inspector.InspectorReader>();
        services.AddSingleton<ConnectionServices>();
        services.AddSingleton<RealtimeDispatcher>();
        services.AddHostedService<RealtimeDispatcherService>();
        services.AddErrors([.. RealtimeErrors.All, .. RoomRuleErrors.All, .. Inspector.InspectorErrors.All]);
        services.AddEvents(RoomRuleCreated.Definition, RoomRuleUpdated.Definition, RoomRuleDeleted.Definition);
        services.AddEventConsumer<RealtimeProjectsConsumer>();
        services.AddJob<RealtimeProjectRef, ForgetProjectJob>(RealtimeJobs.ForgetProject);
        return services;
    }

    /// <summary>
    /// Maps <c>GET /v1/realtime</c> (<c>realtime.connect</c>, tagged <c>client</c>, anonymous: the socket signs in with
    /// its first message) and the room rule endpoints under <c>/v1/realtime/room_rules</c> (tagged <c>management</c>, in
    /// the project the <c>Orvano-Project</c> header names; spec 0044), and the console's stats and inspector endpoints
    /// under <c>/v1/realtime/stats</c> and <c>/v1/realtime/inspector</c> (spec 0050).
    /// </summary>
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
        RoomRuleEndpoints.Map(v1.MapGroup("/realtime/room_rules").WithSurface(ApiSurface.Management).RequiresProject());
        var console = v1.MapGroup("/realtime").WithSurface(ApiSurface.Management).RequiresProject();
        Stats.StatsEndpoints.Map(console);
        Inspector.InspectorEndpoints.Map(console);
        return v1;
    }
}
