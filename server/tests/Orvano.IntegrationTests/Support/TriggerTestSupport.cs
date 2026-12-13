using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.FunctionsTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Helpers for the trigger tests (spec 0064).</summary>
internal static class TriggerTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>A trigger request (<c>/v1/functions/{function}/triggers...</c>) as a console session in a project.</summary>
    public static HttpRequestMessage Triggers(HttpMethod method, TestSession session, string project, string path = "", object? json = null, string function = "hello") =>
        Fn(method, $"/{function}/triggers{path}", session, project, json);

    /// <summary>Creates a trigger and answers its body.</summary>
    public static async Task<JsonElement> CreateTriggerAsync(this HttpClient client, TestSession session, string project, object body, string function = "hello") =>
        await JsonAsync(await client.SendAsync(Triggers(HttpMethod.Post, session, project, "", body, function), Cancel), HttpStatusCode.Created, Cancel);

    /// <summary>Runs the trigger consumer once so its bookmark starts at the log's end (spec 0008).</summary>
    public static Task ArmTriggersAsync(this OrvanoAppFactory host) => host.Consumers().RunConsumerOnceAsync("function_triggers", Cancel);

    /// <summary>Relays the outbox, runs the trigger consumer and then the due jobs once.</summary>
    public static async Task FireTriggersAsync(this OrvanoAppFactory host)
    {
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("function_triggers", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
    }

    /// <summary>The project's queued firings.</summary>
    public static async Task<long> FiringsAsync(string owner, string project) =>
        (await TenancyTestHelpers.ColumnAsync(owner, "SELECT count(*)::text FROM functions.trigger_firings WHERE project_id = $1", Cancel,
            Orvano.Wire.Ids.ProjectId.Parse(project, null).Value)).Select(long.Parse).Single();

    /// <summary>The project's runs with a trigger, newest first, as <c>outcome trigger caller_type depth trigger_id</c>.</summary>
    public static Task<List<string>> TriggeredRunsAsync(string owner, string project) =>
        TenancyTestHelpers.ColumnAsync(owner,
            "SELECT outcome || ' ' || trigger || ' ' || caller_type || ' ' || depth || ' ' || core.typeid('trg', trigger_id) FROM functions.runs WHERE project_id = $1 AND trigger_id IS NOT NULL ORDER BY started_at DESC, id DESC",
            Cancel, Orvano.Wire.Ids.ProjectId.Parse(project, null).Value);
}
