using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.Access;
using Orvano.Infrastructure.Api.Conventions;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Outbound;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Webhooks.Cleanup;
using Orvano.Modules.Webhooks.Delivery;
using Orvano.Modules.Webhooks.Endpoints;
using Orvano.Modules.Webhooks.Persistence;
using Orvano.Wire.Api;
using Orvano.Wire.Events;

namespace Orvano.Modules.Webhooks;

/// <summary>The Webhooks module's two public entry points (spec 0057).</summary>
public static class WebhooksModule
{
    /// <summary>
    /// Registers the module: the <c>Webhooks</c> settings (checked at startup), its DbContext on the <c>webhooks</c>
    /// schema, the outbound guard and the one sender, the <c>webhooks</c> consumer, the deliver, forget and trim jobs,
    /// the four webhook events, the <c>webhook.*</c> errors and the <c>Orvano.Webhooks</c> meter.
    /// </summary>
    public static IServiceCollection AddWebhooksModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddOptions<WebhooksOptions>().BindConfiguration(WebhooksOptions.Section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<WebhooksOptions>, WebhooksOptionsValidator>();
        services.AddOrvanoDbContext<WebhooksDbContext>(WebhooksDbContext.Schema);
        services.AddMetrics();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<WebhooksMetrics>();
        services.TryAddSingleton<IOutboundDns, SystemOutboundDns>();
        services.AddSingleton<WebhookGuard>();
        services.AddSingleton<WebhookSender>();
        services.AddEventConsumer<WebhooksConsumer>();
        services.AddJob<DeliverPayload, DeliverJob>(WebhookJobs.Deliver);
        services.AddJob<WebhookProjectRef, ForgetProjectJob>(WebhookJobs.ForgetProject);
        services.AddJob<NoPayload, TrimMessagesJob>(WebhookJobs.TrimMessages);
        services.AddSchedule(WebhookJobs.TrimMessages.Kind, $"{WebhookJobs.TrimMinute} * * * *", WebhookJobs.TrimMessages, NoPayload.Value);
        services.AddErrors([.. WebhooksErrors.All]);
        services.AddEvents(WebhookCreated.Definition, WebhookUpdated.Definition, WebhookDeleted.Definition, WebhookSecretRotated.Definition);
        return services;
    }

    /// <summary>Maps the webhook endpoints under <c>/v1/webhooks</c>, tagged <c>management</c>, in the project the <c>Orvano-Project</c> header names.</summary>
    public static RouteGroupBuilder MapWebhooksEndpoints(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        WebhookEndpoints.Map(v1.MapGroup("/webhooks").WithSurface(ApiSurface.Management).RequiresProject());
        return v1;
    }
}
