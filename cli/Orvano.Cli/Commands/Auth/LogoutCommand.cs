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
        var stored = context.Config.Load().Instances.ContainsKey(instance.Url);

        if (parse.GetValue(Local))
        {
            if (stored && !context.DryRun)
            {
                Remove(context, instance.Url, null);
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
            throw Retryable(e.Error, instance.Url, fromEnv, sent: false);
        }
        catch (CliException e) when (e.ExitCode == ExitCodes.Unavailable)
        {
            throw Retryable(e, instance.Url, fromEnv, sent: true);
        }

        var removed = !fromEnv && !context.DryRun && stored;
        if (removed)
        {
            Remove(context, instance.Url, credential.Token);
        }

        Print(context, new LogoutResult(dryRun, instance.Url, revoked && !context.DryRun, removed || (context.DryRun && !fromEnv && stored)),
            kind: credential.IsAgent ? "agent token" : "CLI login");
    }

    // Once the request was sent, its answer may be what got lost; asking again is safe either way.
    private static CliException Retryable(CliException error, string url, bool fromEnv, bool sent) =>
        error.As(error.Code, error.Detail, (sent, fromEnv) switch
        {
            (true, true) => $"The server may have revoked the token. Run orvano logout again when {url} answers.",
            (true, false) => $"The server may have revoked the login; the saved token is still here. Run orvano logout again when {url} answers, or orvano logout --local to remove the saved token only.",
            (false, true) => $"Nothing was revoked. Try again when {url} answers.",
            (false, false) => $"Nothing was revoked or removed. Try again when {url} answers, or run orvano logout --local to remove the saved token only.",
        }, ExitCodes.Unavailable);

    // With a token, only that login goes: one saved for the same URL meanwhile stays.
    private static void Remove(CliContext context, string url, string? token) =>
        context.Config.Update(file =>
        {
            if (!file.Instances.TryGetValue(url, out var now) || (token is not null && now.Token != token))
            {
                return;
            }

            file.Instances.Remove(url);
            if (file.DefaultUrl == url)
            {
                file.DefaultUrl = null;
            }
        });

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
