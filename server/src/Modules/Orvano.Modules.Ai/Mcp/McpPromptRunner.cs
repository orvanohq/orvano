using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Orvano.Wire.Mcp;

namespace Orvano.Modules.Ai.Mcp;

/// <summary>
/// The MCP prompts (spec 0069, AC-13 to AC-19): fixed texts from <see cref="McpPrompts"/>, filled with the checked
/// arguments and the token's missing scopes. A prompt reads no project data and makes no request.
/// </summary>
internal sealed partial class McpPromptRunner(AiMetrics metrics, ILogger<McpPromptRunner> logger)
{
    /// <summary>The <c>prompt</c> tag of a name that is not a prompt.</summary>
    public const string Unknown = "unknown";

    /// <summary><c>prompts/list</c>: every prompt, for every token (AC-13).</summary>
    public static ListPromptsResult List() => new()
    {
        Prompts = [.. McpPrompts.All.Select(p => new Prompt
        {
            Name = p.Name,
            Title = p.Title,
            Description = p.Description,
            Arguments = [.. p.Arguments.Select(a => new PromptArgument { Name = a.Name, Description = a.Description, Required = a.Required })],
        })],
    };

    /// <summary><c>prompts/get</c> (AC-14 to AC-19). Throws <see cref="McpProtocolException"/> <c>-32602</c> for bad arguments.</summary>
    public GetPromptResult Get(McpCallerState caller, string? name, IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var prompt = McpPrompts.Find(name);
        if (prompt is null)
        {
            Record(Unknown, "refused", (int)McpErrorCode.InvalidParams);
            throw new McpProtocolException("Unknown prompt. Call prompts/list for the prompts this server offers.", McpErrorCode.InvalidParams);
        }

        try
        {
            var texts = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in arguments ?? new Dictionary<string, JsonElement>())
            {
                texts[key] = value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString() ?? "",
                    JsonValueKind.Null or JsonValueKind.Undefined => "",
                    _ => value.GetRawText(),
                };
            }

            if (!McpPrompts.Check(prompt, texts, out var values, out var error))
            {
                throw new McpProtocolException(error!, McpErrorCode.InvalidParams);
            }

            var text = McpPrompts.Render(prompt, values, [.. caller.Scopes]);
            Record(prompt.Name, "ok", null);
            return new GetPromptResult
            {
                Description = prompt.Description,
                Messages = [new PromptMessage { Role = Role.User, Content = new TextContentBlock { Text = text } }],
            };
        }
        catch (McpProtocolException refused)
        {
            Record(prompt.Name, "refused", (int)refused.ErrorCode);
            throw;
        }
#pragma warning disable CA1031 // Any other failure answers the one internal error, never its details.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            LogFailed(logger, exception, prompt.Name);
            Record(prompt.Name, "error", (int)McpErrorCode.InternalError);
            throw new McpProtocolException(McpRefusals.InternalMessage, McpErrorCode.InternalError);
        }
    }

    private void Record(string prompt, string outcome, int? code)
    {
        metrics.PromptGot(prompt, outcome);
        if (!logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        var codeText = code?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        LogGot(logger, prompt, outcome, codeText);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "MCP prompt {Prompt} answered {Outcome} (code {Code})")]
    private static partial void LogGot(ILogger logger, string prompt, string outcome, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "MCP prompt {Prompt} failed before it could answer")]
    private static partial void LogFailed(ILogger logger, Exception exception, string prompt);
}
