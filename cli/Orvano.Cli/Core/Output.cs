using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Orvano.Cli.Commands.Db;

namespace Orvano.Cli.Core;

/// <summary>
/// Where everything the CLI prints goes (spec 0031, AC-7). Plain text: the result on stdout; prompts, progress,
/// notices and errors on stderr. With <c>--json</c>: exactly one JSON document on stdout on success and nothing on
/// failure, and exactly one JSON error object on stderr on failure; notices are left out so stderr stays parseable.
/// No color and no terminal escape codes either way.
/// </summary>
internal sealed class Output(CliHost host, bool json)
{
    public bool Json { get; } = json;

    /// <summary>The command's result: JSON on stdout, or the text <paramref name="text"/> writes there.</summary>
    public void Result<T>(T value, JsonTypeInfo<T> typeInfo, Action<TextWriter> text)
    {
        if (Json)
        {
            host.Out.WriteLine(JsonSerializer.Serialize(value, typeInfo));
        }
        else
        {
            text(host.Out);
        }

        host.Out.Flush();
    }

    /// <summary>
    /// JSON the CLI builds itself from the server's answers (spec 0070): written with relaxed escaping, so names and
    /// messages stay readable.
    /// </summary>
    public static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The command's result as a JSON tree (spec 0070): the tree on stdout, or the text <paramref name="text"/> writes there.</summary>
    public void Result(JsonNode value, Action<TextWriter> text)
    {
        if (Json)
        {
            host.Out.WriteLine(value.ToJsonString(Relaxed));
        }
        else
        {
            text(host.Out);
        }

        host.Out.Flush();
    }

    /// <summary>A line for the person at the terminal, on stderr. Left out with <c>--json</c>.</summary>
    public void Notice(string line)
    {
        if (!Json)
        {
            host.Error.WriteLine(line);
            host.Error.Flush();
        }
    }

    /// <summary>A line on stderr that shows with <c>--json</c> too (prompts and the device code are for a person).</summary>
    public void Prompt(string line)
    {
        host.Error.Write(line);
        host.Error.Flush();
    }

    /// <summary>One JSON line on stderr (the device prompt with <c>--json</c>).</summary>
    public void PromptJson<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        host.Error.WriteLine(JsonSerializer.Serialize(value, typeInfo));
        host.Error.Flush();
    }

    /// <summary>A text that may repeat what a file or the server holds, with nothing in it that moves the cursor or hides (spec 0104, AC-5).</summary>
    private static string Clean(string text) => string.Join('\n', text.Split('\n').Select(MigrationChanges.Clean));

    /// <summary>The error, on stderr: the JSON error object, or the text form of spec 0031, "Output".</summary>
    public void Error(CliException error)
    {
        if (Json)
        {
            var body = new ErrorBody(error.Code, error.Title, error.Status, error.Detail, error.Hint, error.Errors, error.RequestId, error.DocsUrl,
                error.Progress?.Applied ?? (error.Approval is { } approval ? JsonSerializer.SerializeToNode(approval.Applied, CliJsonContext.Default.IReadOnlyListAppliedFile) : null),
                error.Approval?.Pending, error.PendingApproval, error.Plan, error.Progress?.Left);
            host.Error.WriteLine(JsonSerializer.Serialize(new ErrorOutput(body, error.ExitCode), CliJsonContext.Default.ErrorOutput));
        }
        else
        {
            host.Error.WriteLine($"Error: {Clean(error.Detail)} ({error.Code})");
            foreach (var field in error.Errors)
            {
                host.Error.WriteLine($"  {Clean(field.Field)}: {field.Code}{(string.IsNullOrEmpty(field.Detail) ? "" : $" ({Clean(field.Detail)})")}");
            }

            if (!string.IsNullOrWhiteSpace(error.Hint))
            {
                host.Error.WriteLine($"Hint: {Clean(error.Hint)}");
            }

            if (error.RequestId is not null)
            {
                host.Error.WriteLine($"Request: {error.RequestId}");
            }
        }

        host.Error.Flush();
    }
}
