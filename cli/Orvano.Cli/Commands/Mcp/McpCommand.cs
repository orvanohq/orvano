using System.CommandLine;
using Orvano.Cli.Commands.AgentTokens;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;
using Orvano.Wire.Api;

namespace Orvano.Cli.Commands.Mcp;

/// <summary>
/// <c>orvano mcp</c> (spec 0072): serves the instance's <c>/mcp</c> tools, resources and prompts over stdio for an
/// editor, signed in with the CLI's stored credentials. A CLI login gets a session agent token; an agent token is used
/// as it is. Stdout carries only JSON-RPC lines; everything else goes to stderr.
/// </summary>
internal static class McpCommand
{
    /// <summary>How long a start failure waits for the editor's first request, to answer it with the reason (AC-1).</summary>
    public static readonly TimeSpan FirstLineWait = TimeSpan.FromSeconds(10);

    private const string DocsUrl = "https://orvano.dev/docs/start/local-mcp/";

    private static readonly Option<string[]> Scope = new("--scope")
    {
        Description = "A scope the session's agent token holds, such as database.read; repeat for more. Default: every scope except admin. admin skips every table permission rule.",
    };

    private static readonly Option<string?> Name = new("--name")
    {
        Description = "The session token's name in the console and the audit log. Default: your editor's name, then (orvano mcp).",
    };

    private static readonly Option<string?> ExpiresIn = new("--expires-in")
    {
        Description = "How long each session token works before it is renewed: such as 30m, 8h or 7d (5m to 30d). Default: 8h.",
    };

    private static readonly Option<bool> DryRunOnly = new("--dry-run-only")
    {
        Description = "The agent can preview changes (Orvano-Dry-Run) but never make them. Not the same as --dry-run, which checks the setup and serves nothing.",
    };

    public static Command Create(CliHost host)
    {
        var mcp = new Command("mcp", "Serve this project's MCP tools, resources and prompts over standard input and output, for your editor. Pass --dry-run to check the setup without serving.")
        {
            Scope, Name, ExpiresIn, DryRunOnly,
        };
        mcp.SetAction(Cli.Action(host, RunAsync));
        return mcp;
    }

    private static async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var host = context.Host;
        var say = Say(host);
        SessionSettings settings;
        Credential credential;
        Instance instance;
        ProjectRef project;
        CurrentAgentTokenBody? current = null;
        try
        {
            settings = Settings(parse);
            instance = context.ResolveInstance();
            credential = context.ResolveCredential(instance);
            if (credential.IsAgent && (settings.Name is not null || settings.Scopes.Count > 0 || settings.LifetimeSeconds is not null || settings.DryRunOnly))
            {
                throw CliErrors.Usage(
                    "These flags set up the agent token orvano mcp issues from a CLI login. You are signed in with an agent token, which orvano mcp uses as it is.",
                    "Drop the flags, or sign in with orvano login.");
            }

            using (var api = context.Api(instance, credential))
            {
                project = await context.ResolveProjectAsync(api, instance, cancellationToken, credential, token => current = token).ConfigureAwait(false);
            }

            if (settings.Scopes.Count == 0)
            {
                settings = settings with { Scopes = [.. AgentScopes.All.Where(s => s != AgentScopes.Admin)] };
            }

            if (context.DryRun)
            {
                await DryRunAsync(context, instance, credential, project, settings, current, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception e) when ((e is CliException or NotSentException) && !context.DryRun && !host.InputIsTerminal)
        {
            // AC-1: the editor shows why the server did not start when its first request gets the reason.
            await AnswerFirstLineAsync(host, e is NotSentException notSent ? notSent.Error : (CliException)e, cancellationToken).ConfigureAwait(false);
            throw;
        }

        using var session = new SessionToken(context, instance, credential, project, settings, say);
        if (host.InputIsTerminal)
        {
            say($"orvano mcp talks MCP on standard input and output. Add it to your editor's MCP settings: {DocsUrl}");
        }

        if (current is not null)
        {
            session.UseAgentToken(current);
            say($"Serving MCP for {McpText.Clean(project.Name ?? project.Id)} on {instance.Url} with your agent token {McpText.Clean(current.Id)}.");
        }

        try
        {
            using var relay = new McpRelay(host, instance, session, say);
            var exit = await relay.RunAsync(cancellationToken).ConfigureAwait(false);
            context.ExitCode = exit == ExitCodes.Done ? null : exit;
        }
        catch (Exception e) when (e is not (CliException or NotSentException or OperationCanceledException))
        {
            // AC-5: never an exception's text, which could carry anything.
            say($"orvano mcp stopped on an unexpected error ({e.GetType().Name}).");
            context.ExitCode = ExitCodes.Failed;
        }
    }

    // AC-1: every flag is checked before any call.
    private static SessionSettings Settings(ParseResult parse)
    {
        var scopes = parse.GetValue(Scope) ?? [];
        var unknown = scopes.Where(s => !AgentScopes.IsKnown(s)).Distinct(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            throw CliErrors.Usage(
                $"{string.Join(", ", unknown)} {(unknown.Count == 1 ? "is not an agent scope" : "are not agent scopes")}.",
                $"Use any of {string.Join(", ", AgentScopes.All)}.");
        }

        long? lifetime = parse.GetValue(ExpiresIn) is { } text ? AgentTokenCommands.ParseLifetime(text) : null;
        string? name = null;
        if (parse.GetValue(Name) is { } given)
        {
            name = given.Trim();
            if (name.Length is 0 or > 63 || name.Any(char.IsControl))
            {
                throw CliErrors.Usage("--name must be 1 to 63 characters, with no control characters.", "Pick a shorter name, such as Claude Code.");
            }
        }

        return new SessionSettings(name, [.. scopes.Distinct(StringComparer.Ordinal)], lifetime, parse.GetValue(DryRunOnly));
    }

    // AC-17: check everything, issue nothing, serve nothing.
    private static async Task DryRunAsync(CliContext context, Instance instance, Credential credential, ProjectRef project, SessionSettings settings, CurrentAgentTokenBody? current, CancellationToken cancellationToken)
    {
        var where = McpText.Clean(project.Name ?? project.Id);
        if (current is not null)
        {
            var own = new McpDryRunResult(true, instance.Url, project,
                new McpDryRunToken(current.Id, current.Name, current.Scopes, current.DryRunOnly, current.ExpiresAt), false);
            context.Output.Result(own, CliJsonContext.Default.McpDryRunResult, output =>
                output.WriteLine($"Dry run: orvano mcp would serve {where} on {instance.Url} with your agent token {McpText.Clean(current.Id)}, until {current.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC."));
            return;
        }

        var request = new CreateAgentTokenRequest(settings.Name ?? SessionToken.DefaultName, settings.Scopes, settings.LifetimeSeconds, settings.DryRunOnly);
        NewAgentTokenBody? preview = null;
        using (var api = context.Api(instance, credential))
        {
            await DbCommands.InProjectAsync(project, async () =>
                preview = await api.DryRunAsync(HttpMethod.Post, "/v1/agent_tokens", request, CliJsonContext.Default.CreateAgentTokenRequest,
                    CliJsonContext.Default.NewAgentTokenBody, DbCommands.InProject(project), cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        }

        var token = preview ?? throw CliErrors.Unexpected("The server answered no agent token for the dry run.");
        var result = new McpDryRunResult(true, instance.Url, project, new McpDryRunToken(null, token.Name, token.Scopes, token.DryRunOnly, token.ExpiresAt), false);
        context.Output.Result(result, CliJsonContext.Default.McpDryRunResult, output =>
            output.WriteLine($"Dry run: orvano mcp would serve {where} on {instance.Url} as a new agent token with {string.Join(", ", token.Scopes)}{(token.DryRunOnly ? " (dry run only)" : "")}, until {token.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC. Nothing was issued."));
    }

    // AC-1: waits up to FirstLineWait for the first line; a request gets the start failure as its JSON-RPC error.
    private static async Task AnswerFirstLineAsync(CliHost host, CliException error, CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var read = Task.Run(() => FirstLineAsync(host.OpenStandardInput(), wait.Token));
        var done = await Task.WhenAny(read, Task.Delay(FirstLineWait, wait.Token)).ConfigureAwait(false);
        await wait.CancelAsync().ConfigureAwait(false);
        if (done != read || await read.ConfigureAwait(false) is not { } bytes)
        {
            return;
        }

        var line = McpLine.Classify(bytes);
        if (line.Kind != McpLineKind.Request)
        {
            return;
        }

        try
        {
            var output = host.OpenStandardOutput();
            await output.WriteAsync(JsonRpc.Failure(line.Id, error).Append((byte)'\n').ToArray(), CancellationToken.None).ConfigureAwait(false);
            await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The editor already closed the pipe.
        }
    }

    private static async Task<byte[]?> FirstLineAsync(Stream input, CancellationToken cancellationToken)
    {
        var line = new MemoryStream();
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                var end = Array.IndexOf(buffer, (byte)'\n', 0, read);
                line.Write(buffer, 0, end < 0 ? read : end);
                if (end >= 0)
                {
                    break;
                }

                if (line.Length > McpRelay.MaxLineBytes)
                {
                    return null;
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
        {
            return null;
        }

        var bytes = line.ToArray().AsSpan();
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            bytes = bytes[3..];
        }

        return bytes.TrimEnd((byte)'\r').ToArray();
    }

    /// <summary>One stderr line, written whole and at once: <c>--json</c> does not hide them (AC-5).</summary>
    private static Action<string> Say(CliHost host)
    {
        var gate = new Lock();
        return text =>
        {
            lock (gate)
            {
                host.Error.WriteLine(text);
                host.Error.Flush();
            }
        };
    }
}
