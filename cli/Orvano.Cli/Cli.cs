using System.CommandLine;
using Orvano.Cli.Commands.AgentTokens;
using Orvano.Cli.Commands.Auth;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Commands.Dev;
using Orvano.Cli.Commands.Functions;
using Orvano.Cli.Commands.Link;
using Orvano.Cli.Commands.Realtime;
using Orvano.Cli.Commands.Secrets;
using Orvano.Cli.Commands.Types;
using Orvano.Cli.Commands.Webhooks;
using Orvano.Cli.Core;

namespace Orvano.Cli;

/// <summary>
/// The command tree and the one place every failure becomes its error output and exit code (spec 0031, AC-8): a
/// parse error is <c>cli.usage</c> (2), a <see cref="CliException"/> its own code, Ctrl+C <c>cli.interrupted</c> (130).
/// </summary>
internal static class Cli
{
    public static RootCommand Build(CliHost host)
    {
        var root = new RootCommand("The Orvano command line: sign in, link a folder to a project, run database migrations, generate row types, manage agent tokens and run a local Orvano in Docker.");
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
        root.Add(FunctionCommands.Create(host));
        root.Add(SecretCommands.Create(host));
        return root;
    }

    public static async Task<int> RunAsync(string[] args, CliHost host, CancellationToken cancellationToken, bool handleCtrlC = true)
    {
        var parse = Build(host).Parse(args);
        if (parse.Errors.Count > 0)
        {
            new Output(host, args.Contains("--json")).Error(CliErrors.Usage(string.Join(" ", parse.Errors.Select(e => e.Message))));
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
        };
}
