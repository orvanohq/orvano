using System.CommandLine;
using System.Globalization;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Secrets;

/// <summary>
/// <c>orvano secrets set|list|unset</c> (spec 0060, AC-14): the project secrets every function gets as environment
/// variables. A value is only ever sent: never printed, in <c>--json</c>, <c>--dry-run</c> or an error. An agent token
/// runs every command but <c>unset</c>.
/// </summary>
internal static class SecretCommands
{
    private const string Path = "/v1/secrets";

    public static Command Create(CliHost host)
    {
        var setName = new Argument<string?>("name") { Description = "The secret's name, such as STRIPE_KEY.", Arity = ArgumentArity.ZeroOrOne };
        var setValue = new Argument<string?>("value")
        {
            Description = "The value. Leave it out to read it from standard input, which keeps it out of your shell history.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var envFile = new Option<string?>("--env-file") { Description = "Set every NAME=VALUE line of this file; blank lines and # comments are skipped." };
        var set = new Command("set", "Set a project secret, or every secret in an env file. A set replaces the value; the next call of every function gets it.")
        {
            setName, setValue, envFile,
        };
        set.SetAction(Cli.Action(host, (context, parse, ct) => SetAsync(context, parse.GetValue(setName), parse.GetValue(setValue), parse.GetValue(envFile), ct)));

        var list = new Command("list", "List the project's secret names. Values are never shown.");
        list.SetAction(Cli.Action(host, ListAsync));

        var unsetName = new Argument<string>("name") { Description = "The secret's name." };
        var unset = new Command("unset", "Delete a project secret. The next call of every function no longer gets it.") { unsetName };
        unset.SetAction(Cli.Action(host, (context, parse, ct) => UnsetAsync(context, parse.GetValue(unsetName)!, ct)));

        return new Command("secrets", "Secrets of the project in use, given to every function as environment variables.") { set, list, unset };
    }

    private sealed record Session(ApiClient Api, ProjectRef Project);

    private static async Task<Session> StartAsync(CliContext context, CancellationToken cancellationToken)
    {
        var instance = context.ResolveInstance();
        var credential = context.ResolveCredential(instance);
        var api = context.Api(instance, credential);
        try
        {
            return new Session(api, await context.ResolveProjectAsync(api, instance, cancellationToken, credential).ConfigureAwait(false));
        }
        catch
        {
            api.Dispose();
            throw;
        }
    }

    private static async Task SetAsync(CliContext context, string? name, string? value, string? envFile, CancellationToken cancellationToken)
    {
        List<SetSecretRequest> secrets;
        if (envFile is not null)
        {
            if (name is not null || value is not null)
            {
                throw CliErrors.Usage("Pass either a name with an optional value, or --env-file, not both.");
            }

            secrets = await ReadEnvFileAsync(System.IO.Path.GetFullPath(envFile, context.Host.WorkingDirectory), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (name is null)
            {
                throw CliErrors.Usage("Name the secret, or pass --env-file.");
            }

            if (value is not null)
            {
                // A shown prompt line, so it reaches you with --json too.
                context.Output.Prompt("Warning: a value given as an argument stays in your shell history and the process list. Leave it out to read it from standard input.\n");
            }

            secrets = [new SetSecretRequest(name, value ?? await ReadValueAsync(context, cancellationToken).ConfigureAwait(false))];
        }

        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var saved = new List<SecretBody>(secrets.Count);
        await DbCommands.InProjectAsync(project, async () =>
        {
            foreach (var secret in secrets)
            {
                var body = context.DryRun
                    ? await api.DryRunAsync(HttpMethod.Post, Path, secret, CliJsonContext.Default.SetSecretRequest, CliJsonContext.Default.SecretBody,
                        DbCommands.InProject(project), cancellationToken).ConfigureAwait(false)
                    : await api.PostAsync(Path, secret, CliJsonContext.Default.SetSecretRequest, CliJsonContext.Default.SecretBody, DbCommands.InProject(project),
                        cancellationToken).ConfigureAwait(false);
                if (body is not null)
                {
                    saved.Add(body);
                }
            }
        }).ConfigureAwait(false);

        var names = secrets.Select(s => s.Name).ToList();
        context.Output.Result(new SecretSetResult(context.DryRun ? true : null, project, saved), CliJsonContext.Default.SecretSetResult, output =>
            output.WriteLine(context.DryRun
                ? $"Dry run: the server would set {string.Join(", ", names)}. Nothing was changed."
                : $"Set {string.Join(", ", names)}. Every function gets {(names.Count == 1 ? "it" : "them")} from its next call."));
    }

    /// <summary>Reads a value from standard input to its end, dropping one trailing newline.</summary>
    private static async Task<string> ReadValueAsync(CliContext context, CancellationToken cancellationToken)
    {
        if (context.Host.InputIsTerminal)
        {
            if (!context.Interactive)
            {
                throw CliErrors.InputRequired("The secret's value is needed.", "standard input");
            }

            context.Output.Prompt("Type the value, then press Enter and Ctrl-D (Ctrl-Z then Enter on Windows):\n");
        }

        var text = await context.Host.In.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        if (text.EndsWith("\r\n", StringComparison.Ordinal))
        {
            text = text[..^2];
        }
        else if (text.EndsWith('\n'))
        {
            text = text[..^1];
        }

        if (text.Length == 0)
        {
            throw CliErrors.InputInvalid("The value read from standard input is empty.", "Pipe the value in, such as: printf %s \"$VALUE\" | orvano secrets set NAME");
        }

        return text;
    }

    /// <summary>
    /// The <c>NAME=VALUE</c> lines of an env file: blank lines and lines starting with <c>#</c> skipped, the value
    /// everything after the first <c>=</c> as written. A bad line is named by its number only, never its content.
    /// </summary>
    internal static async Task<List<SetSecretRequest>> ReadEnvFileAsync(string path, CancellationToken cancellationToken)
    {
        string[] lines;
        try
        {
            lines = await File.ReadAllLinesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw CliErrors.InputInvalid($"{path} cannot be read.", "Check the path passed to --env-file.");
        }

        var secrets = new List<SetSecretRequest>();
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            var equals = line.IndexOf('=', StringComparison.Ordinal);
            var name = equals > 0 ? line[..equals].Trim() : "";
            if (name.Length == 0 || !IsName(name) || equals == line.Length - 1)
            {
                throw CliErrors.InputInvalid($"Line {(i + 1).ToString(CultureInfo.InvariantCulture)} of {path} is not NAME=VALUE with a name and a value.",
                    "Each line is NAME=VALUE, a blank line or a # comment. A name is letters, digits and _, not starting with a digit.");
            }

            secrets.Add(new SetSecretRequest(name, line[(equals + 1)..]));
        }

        if (secrets.Count == 0)
        {
            throw CliErrors.InputInvalid($"{path} holds no NAME=VALUE line.", "Add a line such as STRIPE_KEY=sk_live_...");
        }

        return secrets;
    }

    private static bool IsName(string name) =>
        name.Length <= 128 && (char.IsAsciiLetter(name[0]) || name[0] == '_') && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    private static async Task ListAsync(CliContext context, ParseResult parse, CancellationToken cancellationToken)
    {
        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var all = new List<SecretBody>();
        await DbCommands.InProjectAsync(project, async () =>
        {
            string? cursor = null;
            do
            {
                var page = await api.GetAsync($"{Path}?limit=200{(cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}")}", CliJsonContext.Default.SecretPage,
                    cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false);
                all.AddRange(page.Data);
                cursor = page.NextCursor;
            }
            while (cursor is not null);
        }).ConfigureAwait(false);

        context.Output.Result(new SecretListResult(project, all), CliJsonContext.Default.SecretListResult, output =>
        {
            if (all.Count == 0)
            {
                output.WriteLine($"No secrets in {project.Name ?? project.Id}. Set one with orvano secrets set NAME.");
                return;
            }

            output.WriteLine("NAME\tUPDATED");
            foreach (var secret in all)
            {
                output.WriteLine($"{secret.Name}\t{secret.UpdatedAt.ToString("u", CultureInfo.InvariantCulture)}");
            }
        });
    }

    private static async Task UnsetAsync(CliContext context, string name, CancellationToken cancellationToken)
    {
        if (context.ResolveCredential(context.ResolveInstance()).IsAgent)
        {
            throw CliErrors.AgentTokenNotAllowed("secrets unset");
        }

        var session = await StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        await DbCommands.InProjectAsync(project, () => api.DeleteAsync($"{Path}/{Uri.EscapeDataString(name)}",
            DbCommands.InProject(project) with { DryRun = context.DryRun }, cancellationToken)).ConfigureAwait(false);
        context.Output.Result(new SecretUnsetResult(context.DryRun ? true : null, project, name, !context.DryRun), CliJsonContext.Default.SecretUnsetResult,
            output => output.WriteLine(context.DryRun ? $"Dry run: the server would delete the secret {name}. Nothing was deleted." : $"Deleted the secret {name}."));
    }
}
