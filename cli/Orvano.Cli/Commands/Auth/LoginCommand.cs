using System.CommandLine;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Auth;

/// <summary>
/// <c>orvano login</c> (spec 0031, AC-11 and AC-12): the browser device code sign in, or <c>--token</c> for CI. Saves
/// the CLI login under the instance URL and makes that URL the default, unless <c>--print-token</c>.
/// </summary>
internal static class LoginCommand
{
    private static readonly Option<string?> Token = new("--token") { Description = "Sign in with an existing CLI login token (orl_...) or agent token (ora_...), or - to read it from stdin. For CI and agents." };
    private static readonly Option<string?> Name = new("--name") { Description = "The name the console shows for this CLI. Default: orvano CLI on <host name>." };
    private static readonly Option<bool> NoBrowser = new("--no-browser") { Description = "Print the link and code but do not open a browser." };
    private static readonly Option<bool> PrintToken = new("--print-token") { Description = "Print the new token instead of saving it, to store as a CI secret (ORVANO_TOKEN)." };

    public static Command Create(CliHost host)
    {
        var command = new Command("login", "Sign in to an Orvano instance: approve this CLI in the console, or pass --token.") { Token, Name, NoBrowser, PrintToken };
        command.SetAction(Cli.Action(host, RunAsync));
        return command;
    }

    private static async Task RunAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var token = parse.GetValue(Token);
        if (token == "-")
        {
            token = context.Host.In.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(token))
            {
                throw CliErrors.Usage("--token - read no token from stdin.", "Pipe the token in, such as: echo \"$ORVANO_TOKEN\" | orvano login --token -");
            }
        }

        // The shape check comes before any call: an API key never leaves this machine.
        if (token is not null && !InstanceUrl.IsCliToken(token))
        {
            throw CliErrors.TokenUnsupported("--token");
        }

        var instance = context.ResolveInstance();
        if (token is null && context.InCi)
        {
            throw CliErrors.InputRequired("CI is set, so there is nobody to approve a sign in in a browser.", "--token (a token made with orvano login --print-token)");
        }

        using var api = context.Api(instance, token is null ? null : new Credential(token, "flag", null));
        var setup = await api.GetAsync("/v1/setup", CliJsonContext.Default.SetupStatus, cancellationToken, new CallOptions { Authenticated = false }).ConfigureAwait(false);
        if (!setup.Claimed)
        {
            throw CliErrors.InstanceUnclaimed(instance.Url);
        }

        var printToken = parse.GetValue(PrintToken);
        if (token is not null && InstanceUrl.IsAgentToken(token))
        {
            // Spec 0033, AC-23: an agent token is checked against its own endpoint and saved like a CLI login.
            var agent = await CliContext.CurrentAgentAsync(api, cancellationToken).ConfigureAwait(false);
            var keep = !context.DryRun && !printToken;
            if (keep)
            {
                var file = context.Config.Load();
                file.Instances[instance.Url] = new StoredCredential(token, agent.Id, null, agent.ExpiresAt, context.Host.Time.GetUtcNow());
                file.DefaultUrl = instance.Url;
                context.Config.Save(file);
            }

            var result = new AgentLoginResult(context.DryRun ? true : null, instance.Url, "agent", agent, keep, printToken ? token : null);
            context.Output.Result(result, CliJsonContext.Default.AgentLoginResult, text =>
            {
                if (result.Token is not null)
                {
                    text.WriteLine(result.Token);
                    return;
                }

                text.WriteLine($"Signed in to {result.Url} as the agent {agent.Name}, in project {agent.Project.Name} ({agent.Project.Id}).");
                text.WriteLine($"Scopes: {string.Join(", ", agent.Scopes)}{(agent.DryRunOnly ? ", dry run only" : "")}.");
                text.WriteLine(result.Saved
                    ? $"Saved the token in {context.Config.FilePath}. It ends on {agent.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC."
                    : "Dry run: the token works, and nothing was saved.");
            });
            return;
        }

        if (token is not null)
        {
            var session = await api.GetAsync("/v1/account/session", CliJsonContext.Default.SessionBody, cancellationToken).ConfigureAwait(false);
            var saved = !context.DryRun && !printToken;
            if (saved)
            {
                Save(context, instance.Url, token, session.Session, session.Account);
            }

            Print(context, new LoginResult(context.DryRun ? true : null, instance.Url, session.Account, session.Organization, session.Role, session.Access,
                session.Session, saved, 0, printToken ? token : null));
            return;
        }

        if (context.DryRun)
        {
            // A dry run starts no sign in: it checked the instance, and that is all.
            Print(context, new LoginResult(true, instance.Url, null, null, null, null, null, false, 0, null));
            return;
        }

        var exchanged = await DeviceFlowAsync(context, parse, api, instance, cancellationToken).ConfigureAwait(false);
        var newToken = exchanged.Token ?? throw CliErrors.Unexpected("The approved sign in answered no token.");
        if (exchanged.SessionsEnded > 0)
        {
            context.Output.Notice($"Signing in ended {exchanged.SessionsEnded} older CLI login{(exchanged.SessionsEnded == 1 ? "" : "s")} of yours: {string.Join(", ", exchanged.EndedClientNames)}.");
        }

        if (!printToken)
        {
            Save(context, instance.Url, newToken, exchanged.Session, exchanged.Account);
        }

        Print(context, new LoginResult(null, instance.Url, exchanged.Account, exchanged.Organization, exchanged.Role, exchanged.Access,
            exchanged.Session, !printToken, exchanged.SessionsEnded, printToken ? newToken : null));
    }

    // AC-11: start, show the code, open the browser when it is safe, then poll until approved, denied or expired.
    private static async Task<CliLoginToken> DeviceFlowAsync(CliContext context, ParseResult parse, ApiClient api, Instance instance, CancellationToken cancellationToken)
    {
        var clientName = parse.GetValue(Name) is { Length: > 0 } name ? name.Trim() : $"orvano CLI on {context.Host.MachineName}";
        var start = await api.PostAsync("/v1/account/cli_logins", new CliLoginStartRequest(clientName), CliJsonContext.Default.CliLoginStartRequest,
            CliJsonContext.Default.CliLoginStart, new CallOptions { Idempotent = false, Authenticated = false }, cancellationToken).ConfigureAwait(false);
        var deadline = context.Host.Time.GetUtcNow().AddSeconds(start.ExpiresIn);

        var sameOrigin = InstanceUrl.OriginOf(start.VerificationUrl) == instance.Url;
        var opened = false;
        if (context.Interactive && !parse.GetValue(NoBrowser))
        {
            if (sameOrigin)
            {
                opened = context.Host.OpenBrowser(start.VerificationUrl);
            }
            else
            {
                context.Output.Notice($"Warning: the server's public URL ({InstanceUrl.OriginOf(start.VerificationUrl) ?? start.VerificationUrl}) is not {instance.Url}, so no browser was opened. Open the link yourself only if you trust it.");
            }
        }

        if (context.Json)
        {
            context.Output.PromptJson(new DevicePrompt(start.UserCode, start.VerificationUrl, start.ExpiresAt, opened), CliJsonContext.Default.DevicePrompt);
        }
        else
        {
            context.Output.Prompt(
                $"To sign in, open {start.VerificationUrl} and enter this code:\n\n    {start.UserCode}\n\n" +
                $"The code works for {Math.Max(1, start.ExpiresIn / 60)} minutes. Waiting for approval...\n");
        }

        var interval = TimeSpan.FromSeconds(Math.Max(1, start.Interval));
        var wait = interval;
        while (true)
        {
            await context.Host.Delay(wait + context.Host.Jitter(), cancellationToken).ConfigureAwait(false);
            if (context.Host.Time.GetUtcNow() >= deadline)
            {
                throw CliErrors.LoginExpired();
            }

            try
            {
                // Never retried once sent: the token may already exist (AC-18).
                return await api.PostAsync("/v1/account/cli_logins/exchange", new CliLoginExchangeRequest(start.DeviceCode),
                    CliJsonContext.Default.CliLoginExchangeRequest, CliJsonContext.Default.CliLoginToken,
                    new CallOptions
                    {
                        Idempotent = false,
                        Retry = false,
                        Authenticated = false,
                        LostHint = "Run orvano login again: the sign in may have finished on the server.",
                    }, cancellationToken).ConfigureAwait(false);
            }
            catch (NotSentException)
            {
                // Nothing reached the server: try again at the next poll, until the deadline.
                wait = interval;
            }
            catch (CliException e) when (e.Code == "auth.cli_login_pending")
            {
                wait = e.RetryAfter is { } seconds ? TimeSpan.FromSeconds(seconds) : interval;
            }
            catch (CliException e) when (e.Code == "auth.cli_login_slow_down")
            {
                interval = e.RetryAfter is { } seconds ? TimeSpan.FromSeconds(seconds) : interval + TimeSpan.FromSeconds(5);
                wait = interval;
            }
            catch (CliException e) when (e.Code == "auth.cli_login_denied")
            {
                throw CliErrors.LoginDenied();
            }
            catch (CliException e) when (e.Code == "auth.cli_login_not_found")
            {
                throw CliErrors.LoginExpired();
            }
            catch (CliException e) when (e.Code == "cli.timeout" || (e.FromApi && e.Status >= 500))
            {
                // The request reached the server, which may have minted the token: never send it again.
                throw CliErrors.Network(instance.Url, "The sign in may have finished on the server without reaching this CLI. Run orvano login again.");
            }
        }
    }

    /// <summary>Saves the token under the URL and makes the URL the default.</summary>
    internal static void Save(CliContext context, string url, string token, SessionTimes session, SessionAccount account)
    {
        var file = context.Config.Load();
        file.Instances[url] = new StoredCredential(token, session.Id, account.Email, session.ExpiresAt, context.Host.Time.GetUtcNow());
        file.DefaultUrl = url;
        context.Config.Save(file);
    }

    private static void Print(CliContext context, LoginResult result) =>
        context.Output.Result(result, CliJsonContext.Default.LoginResult, text =>
        {
            if (result.Token is not null)
            {
                text.WriteLine(result.Token);
                return;
            }

            if (result.Account is null)
            {
                text.WriteLine($"{result.Url} is an Orvano instance and is set up. Dry run: no sign in was started and nothing was saved.");
                return;
            }

            text.WriteLine($"Signed in to {result.Url} as {result.Account.Name} ({result.Account.Email}).");
            text.WriteLine(result.Organization is null
                ? "You are not a member of an organization here yet, so most commands will be refused."
                : $"Organization: {result.Organization.Name}, role: {result.Role ?? "none"}.");
            text.WriteLine(result.Saved
                ? $"Saved the token in {context.Config.FilePath}. It ends on {result.Session!.ExpiresAt.UtcDateTime:yyyy-MM-dd} at the latest."
                : "Dry run: the token works, and nothing was saved.");
        });
}
