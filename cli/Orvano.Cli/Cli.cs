using System.CommandLine;
using Orvano.Cli.Commands.AgentTokens;
using Orvano.Cli.Commands.Auth;
using Orvano.Cli.Commands.Config;
using Orvano.Cli.Commands.Context;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Commands.Dev;
using Orvano.Cli.Commands.Functions;
using Orvano.Cli.Commands.Init;
using Orvano.Cli.Commands.Link;
using Orvano.Cli.Commands.Logs;
using Orvano.Cli.Commands.Mcp;
using Orvano.Cli.Commands.Realtime;
using Orvano.Cli.Commands.Secrets;
using Orvano.Cli.Commands.Server;
using Orvano.Cli.Commands.Sites;
using Orvano.Cli.Commands.Skills;
using Orvano.Cli.Commands.Storage;
using Orvano.Cli.Commands.Types;
using Orvano.Cli.Commands.Webhooks;
using Orvano.Cli.Core;
using Orvano.Cli.Core.Operations;

namespace Orvano.Cli;

/// <summary>
/// The command tree and the one place every failure becomes its error output and exit code (spec 0031, AC-8): a
/// parse error is <c>cli.usage</c> (2), a <see cref="CliException"/> its own code, Ctrl+C <c>cli.interrupted</c> (130).
/// </summary>
internal static class Cli
{
    public static RootCommand Build(CliHost host)
    {
        var root = new RootCommand("The Orvano command line: sign in, link a folder to a project, run migrations, move files, follow logs, run a local Orvano in Docker, and reach every management operation of the API.");
        root.Add(GlobalOptions.Json);
        root.Add(GlobalOptions.DryRun);
        root.Add(GlobalOptions.NoInput);
        root.Add(GlobalOptions.Url);
        root.Add(GlobalOptions.Project);
        root.Add(LoginCommand.Create(host));
        root.Add(LogoutCommand.Create(host));
        root.Add(WhoamiCommand.Create(host));
        root.Add(LinkCommand.Create(host));
        root.Add(DbCommands.Create(host));
        root.Add(TypesCommand.Create(host));
        root.Add(AgentTokenCommands.Create(host));
        root.Add(RoomRuleCommands.Create(host));
        root.Add(WebhookCommands.Create(host));
        root.Add(DevCommands.Create(host));
        root.Add(ServerCommands.Create(host));
        root.Add(FunctionCommands.Create(host));
        root.Add(SecretCommands.Create(host));
        root.Add(StorageCommands.Create(host));
        root.Add(SiteCommands.Create(host));
        root.Add(LogsCommand.Create(host));
        root.Add(ContextCommand.Create(host));
        root.Add(McpCommand.Create(host));
        root.Add(PlanCommand.Create(host));
        root.Add(ApplyCommand.Create(host));
        root.Add(PullCommand.Create(host));
        root.Add(InitCommand.Create(host));
        root.Add(SkillCommands.Create(host));
        CommandTree.Add(root, host, GeneratedOperations.All, GeneratedOperations.Groups);
        RootHelpAction.AddTo(root);
        return root;
    }

    public static async Task<int> RunAsync(string[] args, CliHost host, CancellationToken cancellationToken, bool handleCtrlC = true)
    {
        // Spec 0070, AC-5: @file is a value read from a file, never a response file of more arguments.
        var parse = Build(host).Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null });
        if (parse.Errors.Count > 0)
        {
            new Output(host, WantsJson(args)).Error(CliErrors.Usage(string.Join(" ", parse.Errors.Select(e => e.Message))));
            return ExitCodes.Usage;
        }

        var configuration = new InvocationConfiguration
        {
            Output = host.Out,
            Error = host.Error,
            EnableDefaultExceptionHandler = false,
        };
        if (!handleCtrlC)
        {
            configuration.ProcessTerminationTimeout = null;
        }

        return await parse.InvokeAsync(configuration, cancellationToken).ConfigureAwait(false);
    }

    // Read by hand, since the line did not parse: --json, or --json=true and --json:true as a parsed line takes them too.
    private static bool WantsJson(string[] args) => args.TakeWhile(a => a != "--").Any(a => a == "--json"
        || ((a.StartsWith("--json=", StringComparison.Ordinal) || a.StartsWith("--json:", StringComparison.Ordinal)) && bool.TryParse(a.AsSpan(7), out var value) && value));

    /// <summary>A command's action: builds the run's context, runs <paramref name="body"/>, and maps what it throws.</summary>
    public static Func<ParseResult, CancellationToken, Task<int>> Action(CliHost host, Func<CliContext, ParseResult, CancellationToken, Task> body) =>
        async (parse, cancellationToken) =>
        {
            var context = new CliContext(host, parse);
            try
            {
                await body(context, parse, cancellationToken).ConfigureAwait(false);
                return context.ExitCode ?? ExitCodes.Done;
            }
            catch (NotSentException e)
            {
                context.Output.Error(e.Error);
                return e.Error.ExitCode;
            }
            catch (CliException e)
            {
                context.Output.Error(e);
                return e.ExitCode;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                context.Output.Error(CliErrors.Interrupted());
                return ExitCodes.Interrupted;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                var error = CliErrors.FileUnreadable(e.Message);
                context.Output.Error(error);
                return error.ExitCode;
            }
            catch (Exception e)
            {
                // The last stop (AC-8): one error object, never a stack trace.
                var error = CliErrors.Internal(e);
                context.Output.Error(error);
                return error.ExitCode;
            }
        };
}
