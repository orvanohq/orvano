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
using Orvano.Modules.Webhooks.Messages;
using Orvano.Modules.Webhooks.Persistence;
using Orvano.Wire.Api;
using Orvano.Wire.Events;

namespace Orvano.Modules.Webhooks;

/// <summary>The Webhooks module's two public entry points (spec 0057).</summary>
public static class WebhooksModule
{
    /// <summary>
    /// Registers the module: the <c>Webhooks</c> settings (checked at startup), its DbContext on the <c>webhooks</c>
    /// schema, the outbound guard and the one sender, the <c>webhooks</c> consumer, the deliver, forget, trim, dispatch
    /// and notify jobs with their schedules, the webhook events, the <c>webhook.*</c> errors and the
    /// <c>Orvano.Webhooks</c> meter.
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
        services.AddSingleton<Contracts.IFailingWebhooks, Endpoints.FailingWebhooksReader>();
        services.TryAddSingleton<IWebhookJitter, WebhookJitter>();
        services.AddEventConsumer<WebhooksConsumer>();
        services.AddJob<DeliverPayload, DeliverJob>(WebhookJobs.Deliver);
        services.AddJob<WebhookProjectRef, ForgetProjectJob>(WebhookJobs.ForgetProject);
        services.AddJob<NoPayload, TrimMessagesJob>(WebhookJobs.TrimMessages);
        services.AddJob<NoPayload, DispatchSweepJob>(WebhookJobs.Dispatch);
        services.AddJob<NotifyDisabledPayload, NotifyDisabledJob>(WebhookJobs.NotifyDisabled);
        services.AddSchedule(WebhookJobs.TrimMessages.Kind, $"{WebhookJobs.TrimMinute} * * * *", WebhookJobs.TrimMessages, NoPayload.Value);
        services.AddSchedule(WebhookJobs.Dispatch.Kind, WebhookJobs.DispatchCron, WebhookJobs.Dispatch, NoPayload.Value);
        services.AddErrors([.. WebhooksErrors.All]);
        services.AddEvents(WebhookCreated.Definition, WebhookUpdated.Definition, WebhookDeleted.Definition, WebhookSecretRotated.Definition,
            WebhookDisabled.Definition, WebhookMessageReplayed.Definition, WebhookRecovered.Definition, WebhookTestSent.Definition);
        return services;
    }

    /// <summary>Maps the webhook endpoints and their delivery log under <c>/v1/webhooks</c>, tagged <c>management</c>, in the project the <c>Orvano-Project</c> header names.</summary>
    public static RouteGroupBuilder MapWebhooksEndpoints(this RouteGroupBuilder v1)
    {
        ArgumentNullException.ThrowIfNull(v1);
        var webhooks = v1.MapGroup("/webhooks").WithSurface(ApiSurface.Management).RequiresProject();
        WebhookEndpoints.Map(webhooks);
        MessageEndpoints.Map(webhooks);
        return v1;
    }
}
