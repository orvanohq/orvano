using System.CommandLine;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Webhooks;

/// <summary>
/// <c>orvano webhooks list</c> (spec 0057): the webhook endpoints of the project in use, with each one's last delivery.
/// Creating, changing and rotating stay in the console and the API, since a create answers a secret.
/// </summary>
internal static class WebhookCommands
{
    private const string Path = "/v1/webhooks";

    public static Command Create(CliHost host)
    {
        var list = new Command("list", "List the project's webhooks, newest first, with each one's last delivery.");
        list.SetAction(Cli.Action(host, ListAsync));
        return new Command("webhooks", "Webhook endpoints of the project in use.") { list };
    }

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
                output.WriteLine(string.Join('\t', webhook.Id, webhook.Url, string.Join(",", webhook.Events), webhook.Enabled ? "yes" : "no", Last(webhook.LastDelivery)));
            }
        });
    }

    private static string Last(WebhookDeliveryBody? delivery) => delivery switch
    {
        null => "none",
        { ResponseStatus: { } status } => $"{delivery.Status} ({status})",
        { Error: { } error } => $"{delivery.Status} ({error})",
        _ => delivery.Status,
    };
}
