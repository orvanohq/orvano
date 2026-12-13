using System.Text.Json;
using Orvano.Contracts;
using Orvano.Wire;

namespace Orvano.Modules.Functions.Runs;

/// <summary>
/// Hands a recorded run to the tenant log stream (spec 0065, AC-2): one entry per shaped log line, then the run end entry.
/// Called only after the run row committed; never waits or throws.
/// </summary>
internal static class RunLogStream
{
    /// <summary>The slack after the run's end a line's own time may have before it is clamped.</summary>
    public static readonly TimeSpan Slack = TimeSpan.FromSeconds(1);

    public static void Write(ITenantLog log, RunToRecord run)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(run);
        var actorType = ActorOf(run.CallerType);
        var actorId = actorType is ActorType.Anonymous ? null : run.CallerId;
        var earliest = run.StartedAt;
        var latest = run.StartedAt + TimeSpan.FromMilliseconds(Math.Max(0, run.DurationMs)) + Slack;

        using (var document = JsonDocument.Parse(run.LogsJson))
        {
            foreach (var line in document.RootElement.EnumerateArray())
            {
                var at = line.GetProperty("at").GetDateTimeOffset();
                at = at < earliest ? earliest : at > latest ? latest : at;
                var fields = line.GetProperty("fields");
                log.Write(TenantLogEntry.FunctionLine(run.ProjectId, run.FunctionId, run.Id, run.RequestId, actorType, actorId, at,
                    line.GetProperty("stream").GetString()!, Level(line.GetProperty("level").GetString()!), line.GetProperty("message").GetString()!,
                    fields.ValueKind == JsonValueKind.Object ? fields : null));
            }
        }

        log.Write(TenantLogEntry.RunEnded(run.ProjectId, run.FunctionId, run.Id, run.RequestId, actorType, actorId, latest - Slack, run.Outcome, run.Status,
            run.DurationMs, run.LogsDropped));
    }

    /// <summary>A run's <c>caller_type</c> as an actor type: <c>guest</c> is <c>anonymous</c>; a triggered run's <c>system</c> stays <c>system</c>.</summary>
    public static ActorType? ActorOf(string callerType) => callerType switch
    {
        "guest" => ActorType.Anonymous,
        "user" => ActorType.User,
        "api_key" => ActorType.ApiKey,
        "agent" => ActorType.Agent,
        "function" => ActorType.Function,
        "account" => ActorType.Account,
        "system" => ActorType.System,
        _ => null,
    };

    private static TenantLogLevel Level(string level) => level switch
    {
        "debug" => TenantLogLevel.Debug,
        "warn" => TenantLogLevel.Warn,
        "error" => TenantLogLevel.Error,
        _ => TenantLogLevel.Info,
    };
}
