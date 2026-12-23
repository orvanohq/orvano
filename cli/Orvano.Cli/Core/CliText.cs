using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;

namespace Orvano.Cli.Core;

/// <summary>Text more than one command prints.</summary>
internal static class CliText
{
    /// <summary>The one place for problems and ideas (spec 0102, AC-1, AC-2), the same in the console, the docs and the README.</summary>
    public const string FeedbackUrl = "https://github.com/orvanohq/orvano/issues/new/choose";
}

/// <summary>The help of <c>orvano</c> itself ends with where to report a problem (spec 0102, AC-2); a command's help does not.</summary>
internal sealed class RootHelpAction(HelpAction inner) : SynchronousCommandLineAction
{
    /// <summary>As the help action it wraps: a command's help shows even when its arguments are missing.</summary>
    public override bool ClearsParseErrors => inner.ClearsParseErrors;

    public override int Invoke(ParseResult parseResult)
    {
        var code = inner.Invoke(parseResult);
        if (parseResult.CommandResult.Command is RootCommand)
        {
            parseResult.InvocationConfiguration.Output.WriteLine($"Report a problem: {CliText.FeedbackUrl}");
        }

        return code;
    }

    /// <summary>Puts this action on the root command's help option.</summary>
    public static void AddTo(RootCommand root)
    {
        var help = root.Options.OfType<HelpOption>().Single();
        help.Action = new RootHelpAction((HelpAction)help.Action!);
    }
}
