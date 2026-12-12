using System.CommandLine;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Webhooks;

/// <summary>
/// <c>orvano webhooks list</c> (spec 0057), and <c>messages</c>, <c>replay</c> and <c>test</c> (spec 0058): the webhook
/// endpoints of the project in use, one endpoint's newest messages, sending a final message again and a signed test
/// event. Creating, changing and rotating stay in the console and the API, since a create answers a secret.
/// </summary>
internal static class WebhookCommands
{
    private const string Path = "/v1/webhooks";

    private const int MessagePage = 100;

    private static readonly string[] Statuses = ["pending", "retrying", "succeeded", "failed", "canceled"];

    public static Command Create(CliHost host)
    {
        var list = new Command("list", "List the project's webhooks, newest first, with each one's last delivery.");
        list.SetAction(Cli.Action(host, ListAsync));

        var messagesWebhook = WebhookArgument();
        var status = new Option<string?>("--status")
        {
            Description = "Only messages of this status: pending, retrying, succeeded, failed or canceled.",
        };
        var messages = new Command("messages", $"List a webhook's newest {MessagePage} messages, newest first, from the last 7 days.") { messagesWebhook, status };
        messages.SetAction(Cli.Action(host, (context, parse, ct) => MessagesAsync(context, parse.GetValue(messagesWebhook)!, parse.GetValue(status), ct)));

        var replayWebhook = WebhookArgument();
        var replayMessage = new Argument<string>("message_id") { Description = "The message to send again (msg_...), one that has ended." };
        var replay = new Command("replay", "Send a message that has ended once more, now, with the same webhook-id and body.") { replayWebhook, replayMessage };
        replay.SetAction(Cli.Action(host, (context, parse, ct) =>
            SendAsync(context, $"{WebhookPath(parse.GetValue(replayWebhook)!)}/messages/{Uri.EscapeDataString(parse.GetValue(replayMessage)!)}/replay", "Replaying", ct)));

        var testWebhook = WebhookArgument();
        var test = new Command("test", "Send a signed webhook.test event to the webhook now.") { testWebhook };
        test.SetAction(Cli.Action(host, (context, parse, ct) =>
            SendAsync(context, $"{WebhookPath(parse.GetValue(testWebhook)!)}/send_test", "Sending test message", ct)));

        return new Command("webhooks", "Webhook endpoints of the project in use.") { list, messages, replay, test };
    }

    private static Argument<string> WebhookArgument() => new("webhook_id") { Description = "The webhook (whk_...), as orvano webhooks list shows it." };

    private static string WebhookPath(string webhookId) => $"{Path}/{Uri.EscapeDataString(webhookId)}";

    private static async Task ListAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        using var api = context.Api(instance, credential);
        var project = await context.ResolveProjectAsync(api, instance, cancellationToken, credential).ConfigureAwait(false);
        var all = new List<WebhookBody>();
        await DbCommands.InProjectAsync(project, async () =>
        {
            string? cursor = null;
            do
            {
                var path = $"{Path}?limit=100{(cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}")}";
                var page = await api.GetAsync(path, CliJsonContext.Default.WebhookPage, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false);
                all.AddRange(page.Data);
                cursor = page.NextCursor;
            }
            while (cursor is not null);
        }).ConfigureAwait(false);

        context.Output.Result(new WebhookListResult(project, all), CliJsonContext.Default.WebhookListResult, output =>
        {
            if (all.Count == 0)
            {
                output.WriteLine($"No webhooks in {project.Name ?? project.Id}. Add one in the console under Webhooks.");
                return;
            }

            output.WriteLine("ID\tURL\tEVENTS\tENABLED\tLAST DELIVERY");
            foreach (var webhook in all)
            {
                var enabled = webhook.Enabled ? "yes" : webhook.DisabledReason == "failing" ? "no (kept failing)" : "no";
                output.WriteLine(string.Join('\t', webhook.Id, webhook.Url, string.Join(",", webhook.Events), enabled, Last(webhook.LastDelivery)));
            }
        });
    }

    private static async Task MessagesAsync(CliContext context, string webhookId, string? status, CancellationToken cancellationToken)
    {
        if (status is not null && !Statuses.Contains(status, StringComparer.Ordinal))
        {
            throw CliErrors.Usage($"--status {status} is not a message status.", "Use pending, retrying, succeeded, failed or canceled.");
        }

        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        using var api = context.Api(instance, credential);
        var project = await context.ResolveProjectAsync(api, instance, cancellationToken, credential).ConfigureAwait(false);
        WebhookMessagePage? page = null;
        await DbCommands.InProjectAsync(project, async () =>
        {
            var path = $"{WebhookPath(webhookId)}/messages?limit={MessagePage}{(status is null ? "" : $"&status={status}")}";
            page = await api.GetAsync(path, CliJsonContext.Default.WebhookMessagePage, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false);
        }).ConfigureAwait(false);

        var data = page?.Data ?? [];
        var more = page?.NextCursor is not null;
        context.Output.Result(new WebhookMessageListResult(project, webhookId, data, more), CliJsonContext.Default.WebhookMessageListResult, output =>
        {
            if (data.Count == 0)
            {
                output.WriteLine(status is null ? "No messages yet." : $"No {status} messages.");
                return;
            }

            output.WriteLine("ID\tCREATED\tEVENT\tSTATUS\tTRIES\tLAST ANSWER");
            foreach (var message in data)
            {
                output.WriteLine(string.Join('\t', message.Id, message.CreatedAt.ToString("u", System.Globalization.CultureInfo.InvariantCulture),
                    message.Test ? $"{message.EventType} (test)" : message.EventType, message.Status, message.AttemptCount, Answer(message)));
            }

            if (more)
            {
                output.WriteLine($"Showing the newest {MessagePage}. The console's Deliveries view pages through the rest.");
            }
        });
    }

    private static async Task SendAsync(CliContext context, string path, string verb, CancellationToken cancellationToken)
    {
        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        using var api = context.Api(instance, credential);
        var project = await context.ResolveProjectAsync(api, instance, cancellationToken, credential).ConfigureAwait(false);
        WebhookMessageBody? message = null;
        await DbCommands.InProjectAsync(project, async () =>
        {
            message = await api.PostAsync(path, new WebhookActionRequest(), CliJsonContext.Default.WebhookActionRequest, CliJsonContext.Default.WebhookMessageBody,
                DbCommands.InProject(project), cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

        var sent = message ?? throw CliErrors.Unexpected("The server answered no message.");
        context.Output.Result(new WebhookMessageResult(project, sent), CliJsonContext.Default.WebhookMessageResult, output =>
            output.WriteLine($"{verb} {sent.Id}. See how it went with: orvano webhooks messages {sent.WebhookId}"));
    }

    private static string Answer(WebhookMessageBody message) => message switch
    {
        { ResponseStatus: { } status, Error: { } error } => $"{status} ({error})",
        { ResponseStatus: { } status } => status.ToString(System.Globalization.CultureInfo.InvariantCulture),
        { Error: { } error } => error,
        _ => "-",
    };

    private static string Last(WebhookDeliveryBody? delivery) => delivery switch
    {
        null => "none",
        { ResponseStatus: { } status } => $"{delivery.Status} ({status})",
        { Error: { } error } => $"{delivery.Status} ({error})",
        _ => delivery.Status,
    };
}
