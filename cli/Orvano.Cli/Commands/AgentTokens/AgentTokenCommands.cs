using System.CommandLine;
using System.Globalization;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.AgentTokens;

/// <summary>
/// <c>orvano agent-tokens create|list|revoke</c> (spec 0033, AC-23): a person issues, lists and revokes the agent
/// tokens of the project in use. An agent token may not run them (<c>cli.agent_token_not_allowed</c>, exit 4).
/// </summary>
internal static class AgentTokenCommands
{
    private static readonly Option<string> Name = new("--name") { Description = "What the agent is, such as Claude Code. Shown in the console and the audit log.", Required = true };
    private static readonly Option<string[]> Scope = new("--scope") { Description = "A scope the agent holds, such as database.read; repeat for more. admin skips every table permission rule.", Required = true, AllowMultipleArgumentsPerToken = true };
    private static readonly Option<string?> ExpiresIn = new("--expires-in") { Description = "How long the token works: minutes, hours or days, such as 30m, 8h or 7d (5m to 30d). Default: 8h." };
    private static readonly Option<bool> DryRunOnly = new("--dry-run-only") { Description = "The agent can preview changes (Orvano-Dry-Run) but never make them." };
    private static readonly Option<bool> All = new("--all") { Description = "Also list revoked and expired tokens." };
    private static readonly Argument<string> Id = new("agent-token-id") { Description = "The token to revoke (agt_...)." };

    public static Command Create(CliHost host)
    {
        var create = new Command("create", "Issue an agent token for the project and print it once.") { Name, Scope, ExpiresIn, DryRunOnly };
        create.SetAction(Cli.Action(host, CreateAsync));
        var list = new Command("list", "List the project's agent tokens, newest first.") { All };
        list.SetAction(Cli.Action(host, ListAsync));
        var revoke = new Command("revoke", "Revoke an agent token: the agent's next call fails.") { Id };
        revoke.SetAction(Cli.Action(host, RevokeAsync));
        return new Command("agent-tokens", "Issue, list and revoke tokens for coding agents in the project.") { create, list, revoke };
    }

    /// <summary>The seconds in <c>30m</c>, <c>8h</c> or <c>7d</c>; anything else is <c>cli.usage</c>.</summary>
    internal static long ParseLifetime(string text)
    {
        if (text.Length >= 2
            && long.TryParse(text.AsSpan(0, text.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var amount)
            && amount > 0)
        {
            long? seconds = text[^1] switch
            {
                'm' => amount * 60,
                'h' => amount * 3600,
                'd' => amount * 86400,
                _ => null,
            };
            if (seconds is { } value)
            {
                return value;
            }
        }

        throw CliErrors.Usage($"--expires-in {text} is not a length of time.", "Use a number and m, h or d, such as 30m, 8h or 7d.");
    }

    private static async Task<(Instance Instance, ApiClient Api, ProjectRef Project)> StartAsync(CliContext context, string command, CancellationToken cancellationToken)
    {
        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        if (credential.IsAgent)
        {
            throw CliErrors.AgentTokenNotAllowed(command);
        }

        var api = context.Api(instance, credential);
        try
        {
            var project = await context.ResolveProjectAsync(api, instance, cancellationToken, credential).ConfigureAwait(false);
            return (instance, api, project);
        }
        catch
        {
            api.Dispose();
            throw;
        }
    }

    private static async Task CreateAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        // The flags are checked before any call.
        long? lifetime = parse.GetValue(ExpiresIn) is { Length: > 0 } text ? ParseLifetime(text) : null;
        var request = new CreateAgentTokenRequest(parse.GetValue(Name)!, parse.GetValue(Scope) ?? [], lifetime, parse.GetValue(DryRunOnly));

        var (_, api, project) = await StartAsync(context, "agent-tokens create", cancellationToken).ConfigureAwait(false);
        using (api)
        {
            NewAgentTokenBody? issued = null;
            await DbCommands.InProjectAsync(project, async () =>
            {
                issued = context.DryRun
                    ? await api.DryRunAsync(HttpMethod.Post, "/v1/agent_tokens", request, CliJsonContext.Default.CreateAgentTokenRequest,
                        CliJsonContext.Default.NewAgentTokenBody, DbCommands.InProject(project), cancellationToken).ConfigureAwait(false)
                    : await api.PostAsync("/v1/agent_tokens", request, CliJsonContext.Default.CreateAgentTokenRequest,
                        CliJsonContext.Default.NewAgentTokenBody, DbCommands.InProject(project), cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);
            var token = issued ?? throw CliErrors.Unexpected("The server answered no agent token.");

            var result = new AgentTokenCreateResult(context.DryRun ? true : null, project, token);
            context.Output.Result(result, CliJsonContext.Default.AgentTokenCreateResult, output =>
            {
                if (context.DryRun)
                {
                    output.WriteLine($"Dry run: the server would issue {token.Name} in {project.Name ?? project.Id} with {string.Join(", ", token.Scopes)}, until {token.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC. Nothing was issued.");
                    return;
                }

                output.WriteLine(token.Token);
                context.Output.Notice($"Issued {token.Name} ({token.Id}) in {project.Name ?? project.Id}, until {token.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC. This is the only time the token is shown: give it to your agent as ORVANO_TOKEN.");
            });
        }
    }

    private static async Task ListAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var (_, api, project) = await StartAsync(context, "agent-tokens list", cancellationToken).ConfigureAwait(false);
        using (api)
        {
            var all = new List<AgentTokenBody>();
            var status = parse.GetValue(All) ? "status=all&" : "";
            await DbCommands.InProjectAsync(project, async () =>
            {
                string? cursor = null;
                do
                {
                    var path = $"/v1/agent_tokens?{status}limit=200{(cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}")}";
                    var page = await api.GetAsync(path, CliJsonContext.Default.AgentTokenPage, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false);
                    all.AddRange(page.Data);
                    cursor = page.NextCursor;
                }
                while (cursor is not null);
            }).ConfigureAwait(false);

            var result = new AgentTokenListResult(project, all);
            context.Output.Result(result, CliJsonContext.Default.AgentTokenListResult, output =>
            {
                if (all.Count == 0)
                {
                    output.WriteLine($"No agent tokens in {project.Name ?? project.Id}. Run orvano agent-tokens create to issue one.");
                    return;
                }

                foreach (var token in all)
                {
                    var flags = token.DryRunOnly ? ", dry run only" : "";
                    output.WriteLine($"{token.Id}  {token.Status,-7}  {token.Name}  ora_...{token.SecretHint}  {string.Join(" ", token.Scopes)}{flags}  ends {token.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC");
                }
            });
        }
    }

    private static async Task RevokeAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var id = parse.GetValue(Id)!;
        if (!id.StartsWith("agt_", StringComparison.Ordinal))
        {
            throw CliErrors.Usage($"{id} is not an agent token ID.", "Pass the token's ID (agt_...), which orvano agent-tokens list shows.");
        }

        var (_, api, project) = await StartAsync(context, "agent-tokens revoke", cancellationToken).ConfigureAwait(false);
        using (api)
        {
            await DbCommands.InProjectAsync(project, () =>
                api.DeleteAsync($"/v1/agent_tokens/{Uri.EscapeDataString(id)}", DbCommands.InProject(project) with { DryRun = context.DryRun }, cancellationToken)).ConfigureAwait(false);

            var result = new AgentTokenRevokeResult(context.DryRun ? true : null, project, id, !context.DryRun);
            context.Output.Result(result, CliJsonContext.Default.AgentTokenRevokeResult, output => output.WriteLine(context.DryRun
                ? $"Dry run: the server would revoke {id}. Nothing was revoked."
                : $"Revoked {id}. The agent's next call fails."));
        }
    }
}
