using System.Text;
using Orvano.Infrastructure.Events;
using Orvano.Wire.Ids;
using Orvano.Wire.Realtime;

namespace Orvano.Modules.Webhooks.Messages;

/// <summary>The test event a webhook can be sent (spec 0058, AC-12).</summary>
internal static class TestMessages
{
    /// <summary>The event type of a test message, which is no event of the log.</summary>
    public const string Type = "webhook.test";

    /// <summary>The most test messages one webhook takes in an hour.</summary>
    public const int PerHour = 10;

    /// <summary><c>{id, type, topic, occurred_at, data: {webhook_id}}</c>, the shape every delivery has.</summary>
    public static string Body(EventId eventId, WebhookId webhookId, DateTimeOffset now)
    {
        var data = EventBodies.WriteObject(writer => writer.WriteString("webhook_id", webhookId.ToString()));
        return Encoding.UTF8.GetString(EventBodies.Serialize(new RealtimeEvent(eventId, Type, Type, now, data, null)));
    }
}
