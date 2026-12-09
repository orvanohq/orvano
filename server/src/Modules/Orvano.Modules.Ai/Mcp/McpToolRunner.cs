using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orvano.Infrastructure.Api;
using Orvano.Infrastructure.Api.InProcess;
using Orvano.Wire.Api;
using Orvano.Wire.Errors;
using Orvano.Wire.Mcp;

namespace Orvano.Modules.Ai.Mcp;

/// <summary>
/// Runs one tool call (spec 0035, AC-7 to AC-10a and AC-15): the arguments become an in process <c>/v1</c> request, its
/// answer becomes the tool result. Checks nothing itself beyond the argument rules: every stage of the pipeline does.
/// </summary>
internal sealed partial class McpToolRunner(
    McpToolCatalog catalog,
    InProcessApi api,
    IOptionsMonitor<AiOptions> options,
    IOptions<ApiOptions> apiOptions,
    AiMetrics metrics,
    TimeProvider time,
    ILogger<McpToolRunner> logger)
{
    /// <summary>The <c>tool</c> tag of a call whose name is not a tool.</summary>
    public const string UnknownTool = "unknown";

    /// <summary>The shape of <paramref name="name"/>, or null when it is not a tool (the metric is recorded under <see cref="UnknownTool"/>).</summary>
    public async Task<McpToolShape?> FindAsync(string name)
    {
        var tools = await catalog.GetAsync().ConfigureAwait(false);
        if (tools.TryGetValue(name, out var tool))
        {
            return tool;
        }

        metrics.ToolCalled(UnknownTool, "error", TimeSpan.Zero);
        return null;
    }

    /// <summary>Runs <paramref name="tool"/> as the caller of <paramref name="outer"/>. Never throws for a refusal: every outcome is a tool result.</summary>
    public async Task<McpToolOutcome> CallAsync(HttpContext outer, McpToolShape tool, IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        ArgumentNullException.ThrowIfNull(outer);
        ArgumentNullException.ThrowIfNull(tool);
        var started = time.GetTimestamp();
        var docs = apiOptions.Value.DocsBaseUrl;
        var settings = options.CurrentValue.Mcp;
        McpToolOutcome outcome;
        int? status = null;
        string? requestId = null;

        var (request, problems) = McpToolRequest.Build(tool, arguments);
        if (request is null)
        {
            outcome = McpToolOutcome.Refused(McpErrors.ArgumentInvalid, $"The arguments of {tool.Name} break its input rules; nothing was sent.", problems, null, docs);
        }
        else
        {
            var inner = new InProcessRequest(request.Operation, request.Method, new PathString(request.Path), QueryString.Create(request.Query.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value))),
                request.Body is null ? null : Encoding.UTF8.GetBytes(request.Body.ToJsonString()),
                McpHeaders.For(outer, request.IdempotencyKey, request.DryRun),
                tool.ReadOnly ? settings.MaxResultBytes : null)
            {
                Features = new Dictionary<Type, object> { [typeof(McpToolCallFeature)] = new McpToolCallFeature(tool.Name) },
            };

            // The client going away does not stop the call (AC-10a): only the tool timeout does, on the host's clock.
            using var timeout = new CancellationTokenSource(settings.ToolTimeout, time);
            try
            {
                var answer = await api.SendAsync(outer, inner, timeout.Token).ConfigureAwait(false);
                status = answer.Status;
                requestId = answer.Headers.TryGetValue(ApiHeaders.RequestId, out var id) ? id : null;
                outcome = timeout.IsCancellationRequested
                    ? TimedOut(settings, requestId, docs)
                    : McpToolOutcome.From(answer.Status, answer.ContentType, answer.Headers, answer.Body, answer.Truncated, docs);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                outcome = TimedOut(settings, requestId, docs);
            }
#pragma warning disable CA1031 // Any failure of the in process run becomes a tool error, never a broken JSON-RPC answer.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                LogFailed(logger, exception, tool.Name);
                outcome = McpToolOutcome.Refused(PlatformErrors.InternalError, "Something went wrong on the server.", [], null, docs, McpOutcomeKind.Error);
            }
        }

        var kind = outcome.Kind switch
        {
            McpOutcomeKind.Ok => "ok",
            McpOutcomeKind.Refused => "refused",
            _ => "error",
        };
        metrics.ToolCalled(tool.Name, kind, time.GetElapsedTime(started));
        LogCalled(logger, tool.Name, kind, status ?? 0, requestId ?? "", outcome.Code ?? "");
        return outcome;
    }

    private static McpToolOutcome TimedOut(McpOptions settings, string? requestId, string docs) =>
        McpToolOutcome.Refused(PlatformErrors.RequestTimeout, $"The tool call ran longer than {settings.ToolTimeout.TotalSeconds:0} seconds and was stopped.",
            [], requestId, docs, McpOutcomeKind.Error, "The call took too long and was stopped. A change it made may still have committed: read before you try again.");

    [LoggerMessage(Level = LogLevel.Information, Message = "MCP tool {Tool} answered {Outcome} (status {Status}, code {Code}, inner request {InnerRequestId})")]
    private static partial void LogCalled(ILogger logger, string tool, string outcome, int status, string innerRequestId, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "MCP tool {Tool} failed before it could answer")]
    private static partial void LogFailed(ILogger logger, Exception exception, string tool);
}
