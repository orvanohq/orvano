using System.CommandLine;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Auth;

/// <summary>
/// <c>orvano whoami</c> (spec 0031, AC-13): who the CLI acts as, on which instance, and the linked project. Refreshes the
/// saved <c>expires_at</c> so the expiry notice stays right.
/// </summary>
internal static class WhoamiCommand
{
    public static Command Create(CliHost host)
    {
        var command = new Command("whoami", "Show the account, organization and role this CLI acts as, and the linked project.");
        command.SetAction(Cli.Action(host, RunAsync));
        return command;
    }

    private static async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        using var api = context.Api(instance, credential);
        if (credential.IsAgent)
        {
            await AgentAsync(context, api, instance, credential, cancellationToken).ConfigureAwait(false);
            return;
        }

        var body = await api.GetAsync("/v1/account/session", CliJsonContext.Default.SessionBody, cancellationToken).ConfigureAwait(false);

        // whoami changes nothing on the server; refreshing the saved expiry is local bookkeeping a dry run skips.
        if (!context.DryRun && credential.Stored is { } stored && stored.ExpiresAt != body.Session.ExpiresAt)
        {
            context.Config.Update(file =>
            {
                if (file.Instances.TryGetValue(instance.Url, out var now) && now.Token == stored.Token)
                {
                    file.Instances[instance.Url] = now with { ExpiresAt = body.Session.ExpiresAt, SessionId = body.Session.Id };
                }
            });
        }

        var project = context.Link is { } link && CliContext.SameUrl(link.Url, instance.Url) ? new ProjectRef(link.ProjectId, link.ProjectName) : null;
        var result = new WhoamiResult(context.DryRun ? true : null, instance.Url, credential.Source, body.Account, body.Organization, body.Role,
            body.Access, body.Session, project);

        context.Output.Result(result, CliJsonContext.Default.WhoamiResult, text =>
        {
            text.WriteLine($"Instance:     {result.Url}");
            text.WriteLine($"Account:      {result.Account.Name} ({result.Account.Email})");
            text.WriteLine($"Organization: {result.Organization?.Name ?? "none"}");
            text.WriteLine($"Role:         {result.Role ?? "none"}");
            text.WriteLine($"Token from:   {(result.Credential == "env" ? "ORVANO_TOKEN" : context.Config.FilePath)}");
            text.WriteLine($"Ends:         {result.Session.IdleExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC if unused, {result.Session.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC at the latest");
            text.WriteLine($"Project:      {(result.Project is { } p ? $"{p.Name} ({p.Id})" : "not linked (run orvano link)")}");
        });
    }

    // Spec 0033, AC-23: an agent token shows the agent, its project, scopes, issuer and expiry.
    private static async Task AgentAsync(CliContext context, ApiClient api, Instance instance, Credential credential, CancellationToken cancellationToken)
    {
        var agent = await CliContext.CurrentAgentAsync(api, cancellationToken).ConfigureAwait(false);
        var result = new AgentWhoamiResult(context.DryRun ? true : null, instance.Url, "agent", credential.Source, agent);
        context.Output.Result(result, CliJsonContext.Default.AgentWhoamiResult, text =>
        {
            text.WriteLine($"Instance:     {result.Url}");
            text.WriteLine("Kind:         agent");
            text.WriteLine($"Agent:        {agent.Name} ({agent.Id})");
            text.WriteLine($"Project:      {agent.Project.Name} ({agent.Project.Id})");
            text.WriteLine($"Scopes:       {string.Join(", ", agent.Scopes)}");
            text.WriteLine($"Dry run only: {(agent.DryRunOnly ? "yes" : "no")}");
            text.WriteLine($"Issued by:    {agent.IssuedBy.Name ?? agent.IssuedBy.Id}");
            text.WriteLine($"Token from:   {(result.Credential == "env" ? "ORVANO_TOKEN" : context.Config.FilePath)}");
            text.WriteLine($"Ends:         {agent.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC");
        });
    }
}
