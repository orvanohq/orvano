using System.CommandLine;
using System.Globalization;
using System.Text;
using Orvano.Cli.Commands.Db;
using Orvano.Cli.Core;

namespace Orvano.Cli.Commands.Functions;

/// <summary>
/// <c>orvano functions invoke</c> and <c>orvano functions runs list|get</c> (spec 0062): call a deployed function and read
/// its runs. A CLI login calls through <c>function.test_invoke</c>, the <c>management</c> twin, which passes the
/// function's invoke rule as a member; an agent token calls <c>function.invoke</c> under its own scope and rules.
/// </summary>
internal static class FunctionCallCommands
{
    /// <summary>A call may run up to five minutes on the server, plus a cold start.</summary>
    private static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(6);
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static Command Invoke(CliHost host)
    {
        var name = new Argument<string>("name") { Description = "The function's name." };
        var method = new Option<string>("--method", "-X") { Description = "The HTTP method the function sees. Default POST.", DefaultValueFactory = _ => "POST" };
        var path = new Option<string>("--path") { Description = "The path after the function's name, starting with /. Default /.", DefaultValueFactory = _ => "/" };
        var query = new Option<string?>("--query") { Description = "The query string the function sees, without the leading ?." };
        var header = new Option<string[]>("--header", "-H") { Description = "A request header as \"Name: value\". Repeat for more.", AllowMultipleArgumentsPerToken = false };
        var data = new Option<string?>("--data", "-d") { Description = "The request body as text." };
        var dataFile = new Option<string?>("--data-file") { Description = "A file whose bytes are the request body." };
        var output = new Option<string?>("--output", "-o") { Description = "Write the answer's body to this file instead of printing it." };
        var invoke = new Command("invoke",
            "Call a deployed function and print what it answered. A CLI login calls it as a member, past its invoke rule; an agent token calls it under its rules.")
        {
            name, method, path, query, header, data, dataFile, output,
        };
        invoke.SetAction(Cli.Action(host, (context, parse, ct) => InvokeAsync(context, parse.GetValue(name)!, parse.GetValue(method)!, parse.GetValue(path)!,
            parse.GetValue(query), parse.GetValue(header) ?? [], parse.GetValue(data), parse.GetValue(dataFile), parse.GetValue(output), ct)));
        return invoke;
    }

    public static Command Runs(CliHost host)
    {
        var listName = new Argument<string>("name") { Description = "The function's name." };
        var outcome = new Option<string?>("--outcome") { Description = "Only runs that ended this way: ok, timeout, crashed, failed and so on." };
        var limit = new Option<int>("--limit") { Description = "How many runs to show, newest first: 1 to 200. Default 20.", DefaultValueFactory = _ => 20 };
        var list = new Command("list", "List a function's runs, newest first.") { listName, outcome, limit };
        list.SetAction(Cli.Action(host, (context, parse, ct) => ListAsync(context, parse.GetValue(listName)!, parse.GetValue(outcome), parse.GetValue(limit), ct)));

        var getName = new Argument<string>("name") { Description = "The function's name." };
        var run = new Argument<string>("run") { Description = "The run's ID (run_...), from runs list or the Orvano-Run header." };
        var get = new Command("get", "Show one run with the lines its function wrote.") { getName, run };
        get.SetAction(Cli.Action(host, (context, parse, ct) => GetAsync(context, parse.GetValue(getName)!, parse.GetValue(run)!, ct)));

        return new Command("runs", "A function's runs and their logs.") { list, get };
    }

    private static string FunctionPath(string name) => $"/v1/functions/{Uri.EscapeDataString(name)}";

    private static async Task InvokeAsync(CliContext context, string name, string method, string path, string? query, string[] headers, string? data,
        string? dataFile, string? output, CancellationToken cancellationToken)
    {
        if (data is not null && dataFile is not null)
        {
            throw CliErrors.Usage("Pass --data or --data-file, not both.");
        }

        var sent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in headers)
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                throw CliErrors.InputInvalid($"{line} is not a header.", "Write each header as \"Name: value\".");
            }

            var headerName = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            sent[headerName] = sent.TryGetValue(headerName, out var before) ? $"{before}, {value}" : value;
        }

        string? body = data;
        var encoding = "utf8";
        if (dataFile is not null)
        {
            var file = Path.GetFullPath(dataFile, context.Host.WorkingDirectory);
            if (!File.Exists(file))
            {
                throw CliErrors.InputInvalid($"{file} does not exist.", "Pass --data-file with a file you can read.");
            }

            // A file that is valid UTF-8 is sent as text; any other bytes go as base64 (spec 0062, AC-20).
            var bytes = await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false);
            try
            {
                body = StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                body = Convert.ToBase64String(bytes);
                encoding = "base64";
            }
        }

        var request = new FunctionCallRequestBody(method.ToUpperInvariant(), path, query, sent.Count == 0 ? null : sent, body, encoding);
        var agent = context.ResolveCredential(context.ResolveInstance()).IsAgent;
        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var route = $"{FunctionPath(name)}/{(agent ? "invoke" : "test_invoke")}";

        // A retry would run the function again, so a call is sent once.
        var options = DbCommands.InProject(project) with { Retry = false, Idempotent = false, Timeout = CallTimeout };
        FunctionCallResultBody? result = null;
        await DbCommands.InProjectAsync(project, async () =>
        {
            result = context.DryRun
                ? await api.DryRunAsync(HttpMethod.Post, route, request, CliJsonContext.Default.FunctionCallRequestBody, CliJsonContext.Default.FunctionCallResultBody,
                    options, cancellationToken).ConfigureAwait(false)
                : await api.CallAsync(HttpMethod.Post, route, request, CliJsonContext.Default.FunctionCallRequestBody, CliJsonContext.Default.FunctionCallResultBody,
                    options, cancellationToken).ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (!context.DryRun && output is not null && result?.Body is { } answered)
        {
            var bytes = result.BodyEncoding == "base64" ? Convert.FromBase64String(answered) : Encoding.UTF8.GetBytes(answered);
            await File.WriteAllBytesAsync(Path.GetFullPath(output, context.Host.WorkingDirectory), bytes, cancellationToken).ConfigureAwait(false);
        }

        // The summary goes to stderr, so stdout holds the function's body alone and pipes cleanly.
        if (!context.DryRun && result is not null)
        {
            context.Output.Notice($"{name} answered {result.Status} in {result.DurationMs} ms{(result.ColdStart ? " (cold start)" : "")}. Run {result.RunId}.");
            if (output is not null && result.Body is { Length: > 0 })
            {
                context.Output.Notice($"Wrote the body to {output}.");
            }
            else if (result.BodyEncoding == "base64" && result.Body is { Length: > 0 } binary)
            {
                context.Output.Notice($"The body is {Convert.FromBase64String(binary).Length} bytes that are not text. Pass --output <file> to save it.");
            }

            if (result.Status >= 400)
            {
                context.ExitCode = ExitCodes.Failed;
            }
        }

        context.Output.Result(new InvokeResult(context.DryRun ? true : null, project, name, result), CliJsonContext.Default.InvokeResult, writer =>
        {
            if (context.DryRun || result is null)
            {
                writer.WriteLine($"Dry run: you may call {name} and it has an active deployment. Nothing was run.");
                return;
            }

            if (output is null && result.BodyEncoding != "base64" && result.Body is { Length: > 0 } text)
            {
                writer.Write(text);

                // The body as the function sent it, for a pipe or a file; in a terminal the prompt gets its own line.
                if (context.Host.OutputIsTerminal && !text.EndsWith('\n'))
                {
                    writer.WriteLine();
                }
            }
        });
    }

    private static async Task ListAsync(CliContext context, string name, string? outcome, int limit, CancellationToken cancellationToken)
    {
        if (limit is < 1 or > 200)
        {
            throw CliErrors.Usage("--limit is a number from 1 to 200.");
        }

        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        var query = $"?limit={limit.ToString(CultureInfo.InvariantCulture)}{(outcome is null ? "" : $"&outcome={Uri.EscapeDataString(outcome)}")}";
        RunPage? page = null;
        await DbCommands.InProjectAsync(project, async () => page = await api.GetAsync($"{FunctionPath(name)}/runs{query}", CliJsonContext.Default.RunPage,
            cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false)).ConfigureAwait(false);
        var runs = page!.Data;
        context.Output.Result(new RunListResult(project, name, runs), CliJsonContext.Default.RunListResult, writer =>
        {
            if (runs.Count == 0)
            {
                writer.WriteLine($"{name} has no runs{(outcome is null ? "" : $" that ended {outcome}")}.");
                return;
            }

            writer.WriteLine("RUN\tSTARTED\tOUTCOME\tSTATUS\tMS\tTRIGGER\tCALLER");
            foreach (var r in runs)
            {
                writer.WriteLine(string.Join('\t', r.Id, r.StartedAt.ToString("u", CultureInfo.InvariantCulture), r.Outcome,
                    r.Status?.ToString(CultureInfo.InvariantCulture) ?? "-", r.DurationMs.ToString(CultureInfo.InvariantCulture), r.Trigger,
                    r.CallerId is null ? r.CallerType : $"{r.CallerType} {r.CallerId}"));
            }
        });
    }

    private static async Task GetAsync(CliContext context, string name, string run, CancellationToken cancellationToken)
    {
        var session = await FunctionCommands.StartAsync(context, cancellationToken).ConfigureAwait(false);
        using var api = session.Api;
        var project = session.Project;
        RunDetailBody? detail = null;
        await DbCommands.InProjectAsync(project, async () => detail = await api.GetAsync($"{FunctionPath(name)}/runs/{Uri.EscapeDataString(run)}",
            CliJsonContext.Default.RunDetailBody, cancellationToken, DbCommands.InProject(project)).ConfigureAwait(false)).ConfigureAwait(false);
        var d = detail!;
        context.Output.Result(new RunGetResult(project, name, d), CliJsonContext.Default.RunGetResult, writer =>
        {
            writer.WriteLine($"Run {d.Id}: {d.Method} by {d.CallerType} ({d.Trigger}), {d.Outcome}{(d.Status is { } s ? $" {s}" : "")} in {d.DurationMs} ms, started {d.StartedAt.ToString("u", CultureInfo.InvariantCulture)}.");
            foreach (var line in d.Logs)
            {
                // A later line of the message is set in, so it never looks like a log line of its own.
                var text = string.Join("\n    ", $"{line.Message}{(line.Fields is { } f ? " " + f.GetRawText() : "")}".ReplaceLineEndings("\n").Split('\n').Select(MigrationChanges.CleanLog));
                writer.WriteLine($"{line.At.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} {line.Level,-5} {text}");
            }

            if (d.LogsDropped > 0 || !d.LogsComplete)
            {
                writer.WriteLine(d.LogsDropped > 0 ? $"{d.LogsDropped} lines were left out (over the caps)." : "Some lines of this run were not captured.");
            }
        });
    }
}
