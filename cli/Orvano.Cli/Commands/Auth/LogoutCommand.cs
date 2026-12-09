using System.CommandLine;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Auth;

/// <summary>
/// <c>orvano logout [--local]</c> (spec 0031, AC-13): revokes the CLI login on the server, then removes the saved
/// token for that URL. With <c>ORVANO_TOKEN</c> it revokes that token and leaves the file alone.
/// </summary>
internal static class LogoutCommand
{
    private static readonly Option<bool> Local = new("--local") { Description = "Remove the saved token without calling the server (it stays valid there until it expires or you sign out everywhere)." };

    public static Command Create(CliHost host)
    {
        var command = new Command("logout", "Sign this CLI out: revoke its login on the server and remove the saved token.") { Local };
        command.SetAction(Cli.Action(host, RunAsync));
        return command;
    }

    private static async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var instance = context.ResolveInstance();
        var dryRun = context.DryRun ? true : (bool?)null;
        var file = context.Config.Load();
        var stored = file.Instances.ContainsKey(instance.Url);

        if (parse.GetValue(Local))
        {
            if (stored && !context.DryRun)
            {
                Remove(context, file, instance.Url);
            }

            Print(context, new LogoutResult(dryRun, instance.Url, false, stored), local: true);
            return;
        }

        var fromEnv = context.Env("ORVANO_TOKEN") is not null;
        if (!fromEnv && !stored)
        {
            Print(context, new LogoutResult(dryRun, instance.Url, false, false));
            return;
        }

        var credential = context.ResolveCredential(instance);
        using var api = context.Api(instance, credential);
        bool revoked;
        try
        {
            // A dry run sends the same delete with Orvano-Dry-Run: the server checks it and ends nothing.
            // Spec 0033, AC-23: an agent token revokes itself.
            await api.DeleteAsync(credential.IsAgent ? "/v1/agent_token" : "/v1/account/session", new CallOptions { DryRun = context.DryRun }, cancellationToken).ConfigureAwait(false);
            revoked = true;
        }
        catch (CliException e) when (e.Status == 401)
        {
            // The token was already ended or expired: nothing left to revoke, so the file can go.
            revoked = false;
        }
        catch (NotSentException e)
        {
            throw Retryable(e.Error, instance.Url, fromEnv);
        }
        catch (CliException e) when (e.ExitCode == ExitCodes.Unavailable)
        {
            throw Retryable(e, instance.Url, fromEnv);
        }

        var removed = !fromEnv && !context.DryRun && stored;
        if (removed)
        {
            Remove(context, file, instance.Url);
        }

        Print(context, new LogoutResult(dryRun, instance.Url, revoked && !context.DryRun, removed || (context.DryRun && !fromEnv && stored)),
            kind: credential.IsAgent ? "agent token" : "CLI login");
    }

    private static CliException Retryable(CliException error, string url, bool fromEnv) =>
        error.As(error.Code, error.Detail, fromEnv
            ? $"Nothing was revoked. Try again when {url} answers."
            : $"Nothing was revoked or removed. Try again when {url} answers, or run orvano logout --local to remove the saved token only.", ExitCodes.Unavailable);

    private static void Remove(CliContext context, CredentialsFile file, string url)
    {
        file.Instances.Remove(url);
        if (file.DefaultUrl == url)
        {
            file.DefaultUrl = null;
        }

        context.Config.Save(file);
    }

    private static void Print(CliContext context, LogoutResult result, bool local = false, string kind = "CLI login") =>
        context.Output.Result(result, CliJsonContext.Default.LogoutResult, text =>
        {
            var prefix = result.DryRun == true ? "Dry run: would have " : "";
            if (local)
            {
                // --local never calls the server, so say nothing about the login's state there.
                text.WriteLine(result.Removed
                    ? $"{(prefix.Length > 0 ? prefix + "removed" : "Removed")} the saved token for {result.Url} from {context.Config.FilePath}. The CLI login stays valid on the server until it ends or you sign out everywhere in the console."
                    : $"Nothing to do: no saved CLI login for {result.Url}.");
                return;
            }

            if (!result.Revoked && !result.Removed)
            {
                text.WriteLine(result.DryRun == true
                    ? $"Dry run: the server accepted the sign out for {result.Url}. Nothing was revoked or removed."
                    : $"Nothing to do: no saved CLI login for {result.Url}.");
                return;
            }

            if (result.Revoked)
            {
                text.WriteLine($"Signed out of {result.Url}. The {kind} is revoked.");
            }
            else if (result.DryRun != true)
            {
                text.WriteLine($"The {kind} for {result.Url} had already ended.");
            }

            if (result.Removed)
            {
                text.WriteLine($"{(prefix.Length > 0 ? prefix + "removed" : "Removed")} the saved token from {context.Config.FilePath}.");
            }
        });
}
