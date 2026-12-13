using System.Text.Json;
using System.Text.Json.Serialization;
using Orvano.Infrastructure.Api.Contract;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Runs;

/// <summary>
/// One call of a function that reached the executor (spec 0062, AC-11), or a triggered try refused before it (spec 0064, AC-14). It
/// holds no path, query, body, header value or key.
/// </summary>
/// <param name="Id">The run ID (<c>run_</c>), also sent to the function as <c>Orvano-Run</c>.</param>
/// <param name="FunctionId">The function called.</param>
/// <param name="DeploymentId">The deployment that ran, or null when a triggered try found none or passed the depth cap.</param>
/// <param name="ParentRunId">The run whose function key made this call, or null.</param>
/// <param name="Trigger"><c>http</c> (<c>/fn</c>), <c>call</c> (<c>function.invoke</c>), <c>event</c> or <c>cron</c> (a trigger).</param>
/// <param name="TriggerId">The trigger that fired an <c>event</c> or <c>cron</c> run, else null.</param>
/// <param name="CallerType"><c>guest</c>, <c>user</c>, <c>api_key</c>, <c>agent</c>, <c>function</c>, <c>account</c> (a member on <c>function.test_invoke</c>) or <c>system</c> (a trigger).</param>
/// <param name="CallerId">The caller's prefixed ID, or null for a guest or a trigger.</param>
/// <param name="Method">The HTTP method.</param>
/// <param name="Depth">How deep in a chain of function key calls: 1 for a call from outside.</param>
/// <param name="RequestId">The request ID of the call.</param>
/// <param name="Outcome"><c>ok</c>, <c>timeout</c>, <c>out_of_memory</c>, <c>crashed</c>, <c>start_failed</c>, <c>response_too_large</c>, <c>bad_answer</c>, <c>busy</c>, <c>unavailable</c>, <c>failed</c>, <c>canceled</c>, or for a triggered try <c>not_deployed</c>, <c>secrets_unavailable</c> or <c>depth_exceeded</c>.</param>
/// <param name="Status">The function's status, for <c>ok</c>.</param>
/// <param name="DurationMs">How long the executor took, cold start included.</param>
/// <param name="ColdStart">Whether a new container was started.</param>
/// <param name="StartedAt">When the call started.</param>
internal sealed record FunctionRun(
    RunId Id,
    FunctionId FunctionId,
    DeploymentId? DeploymentId,
    RunId? ParentRunId,
    string Trigger,
    TriggerId? TriggerId,
    string CallerType,
    string? CallerId,
    string Method,
    int Depth,
    RequestId RequestId,
    string Outcome,
    int? Status,
    long DurationMs,
    bool ColdStart,
    DateTimeOffset StartedAt);

/// <summary>A run with its log lines (spec 0062, AC-13, AC-14).</summary>
/// <param name="Id">The run ID (<c>run_</c>), also sent to the function as <c>Orvano-Run</c>.</param>
/// <param name="FunctionId">The function called.</param>
/// <param name="DeploymentId">The deployment that ran, or null when a triggered try found none or passed the depth cap.</param>
/// <param name="ParentRunId">The run whose function key made this call, or null.</param>
/// <param name="Trigger"><c>http</c> (<c>/fn</c>), <c>call</c> (<c>function.invoke</c>), <c>event</c> or <c>cron</c> (a trigger).</param>
/// <param name="TriggerId">The trigger that fired an <c>event</c> or <c>cron</c> run, else null.</param>
/// <param name="CallerType"><c>guest</c>, <c>user</c>, <c>api_key</c>, <c>agent</c>, <c>function</c>, <c>account</c> (a member on <c>function.test_invoke</c>) or <c>system</c> (a trigger).</param>
/// <param name="CallerId">The caller's prefixed ID, or null for a guest or a trigger.</param>
/// <param name="Method">The HTTP method.</param>
/// <param name="Depth">How deep in a chain of function key calls: 1 for a call from outside.</param>
/// <param name="RequestId">The request ID of the call.</param>
/// <param name="Outcome"><c>ok</c>, <c>timeout</c>, <c>out_of_memory</c>, <c>crashed</c>, <c>start_failed</c>, <c>response_too_large</c>, <c>bad_answer</c>, <c>busy</c>, <c>unavailable</c>, <c>failed</c>, <c>canceled</c>, or for a triggered try <c>not_deployed</c>, <c>secrets_unavailable</c> or <c>depth_exceeded</c>.</param>
/// <param name="Status">The function's status, for <c>ok</c>.</param>
/// <param name="DurationMs">How long the executor took, cold start included.</param>
/// <param name="ColdStart">Whether a new container was started.</param>
/// <param name="StartedAt">When the call started.</param>
/// <param name="Logs">The lines the function wrote during the call, redacted and shaped.</param>
/// <param name="LogsDropped">Lines past a cap, or whose fields were too large.</param>
/// <param name="LogsComplete">Whether every line of the call was captured and kept.</param>
internal sealed record FunctionRunDetail(
    RunId Id,
    FunctionId FunctionId,
    DeploymentId? DeploymentId,
    RunId? ParentRunId,
    string Trigger,
    TriggerId? TriggerId,
    string CallerType,
    string? CallerId,
    string Method,
    int Depth,
    RequestId RequestId,
    string Outcome,
    int? Status,
    long DurationMs,
    bool ColdStart,
    DateTimeOffset StartedAt,
    IReadOnlyList<FunctionRunLog> Logs,
    int LogsDropped,
    bool LogsComplete)
{
    public static FunctionRunDetail Of(FunctionRun r, IReadOnlyList<FunctionRunLog> logs, int dropped, bool complete) =>
        new(r.Id, r.FunctionId, r.DeploymentId, r.ParentRunId, r.Trigger, r.TriggerId, r.CallerType, r.CallerId, r.Method, r.Depth, r.RequestId, r.Outcome, r.Status,
            r.DurationMs, r.ColdStart, r.StartedAt, logs, dropped, complete);
}

/// <summary>One log line of a run (spec 0062, AC-13).</summary>
/// <param name="At">When the executor read it (Docker's timestamp).</param>
/// <param name="Stream"><c>stdout</c> or <c>stderr</c>.</param>
/// <param name="Level"><c>debug</c>, <c>info</c>, <c>warn</c> or <c>error</c>.</param>
/// <param name="Message">The line, or a structured line's message, with secrets replaced by <c>[redacted]</c>.</param>
/// <param name="Fields">A structured line's other members, or null.</param>
internal sealed record FunctionRunLog(DateTimeOffset At, string Stream, string Level, string Message, RunLogFields? Fields);

/// <summary>A structured log line's members other than its message and level.</summary>
[FreeFormObject]
[JsonConverter(typeof(RunLogFieldsConverter))]
internal sealed class RunLogFields(JsonElement value)
{
    /// <summary>The members as JSON.</summary>
    public JsonElement Value { get; } = value;
}

/// <summary>Reads and writes <see cref="RunLogFields"/> as the plain object it holds.</summary>
internal sealed class RunLogFieldsConverter : JsonConverter<RunLogFields>
{
    public override RunLogFields Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = JsonElement.ParseValue(ref reader);
        return value.ValueKind == JsonValueKind.Object ? new RunLogFields(value) : throw new JsonException("fields is a JSON object.");
    }

    public override void Write(Utf8JsonWriter writer, RunLogFields value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        value.Value.WriteTo(writer);
    }
}
