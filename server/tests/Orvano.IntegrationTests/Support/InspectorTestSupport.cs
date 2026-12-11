using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Realtime.Inspector;
using Orvano.Wire;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The live event inspector from a test (spec 0050): open, read, and the audit rows a start writes.</summary>
internal static class InspectorTestSupport
{
    public const string OpenPath = "/v1/realtime/inspector";
    public const string ReadPath = "/v1/realtime/inspector/events";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Starts an inspector as <paramref name="session"/> and answers its cursor.</summary>
    public static async Task<string> OpenInspectorAsync(this HttpClient client, TestSession session, string project)
    {
        var opened = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, OpenPath, session, project), Cancel), HttpStatusCode.OK, Cancel);
        return opened.GetProperty("cursor").GetString()!;
    }

    /// <summary>The read request for a cursor, with any extra query (<c>channel=…</c>, <c>types=…</c>, <c>limit=…</c>).</summary>
    public static HttpRequestMessage ReadRequest(TestSession session, string project, string? cursor, string? query = null) =>
        InProject(HttpMethod.Get, ReadUri(cursor, query), session, project);

    /// <summary>The read path with its query.</summary>
    public static string ReadUri(string? cursor, string? query = null)
    {
        var parts = new List<string>();
        if (cursor is not null)
        {
            parts.Add("cursor=" + Uri.EscapeDataString(cursor));
        }

        if (query is not null)
        {
            parts.Add(query);
        }

        return parts.Count == 0 ? ReadPath : ReadPath + "?" + string.Join('&', parts);
    }

    /// <summary>Reads one page and answers it.</summary>
    public static async Task<JsonElement> ReadInspectorAsync(this HttpClient client, TestSession session, string project, string cursor, string? query = null) =>
        await JsonAsync(await client.SendAsync(ReadRequest(session, project, cursor, query), Cancel), HttpStatusCode.OK, Cancel);

    /// <summary>Reads until <c>caught_up</c> and answers every event, oldest first.</summary>
    public static async Task<(List<JsonElement> Events, string Cursor)> ReadAllAsync(this HttpClient client, TestSession session, string project, string cursor, string? query = null)
    {
        var events = new List<JsonElement>();
        for (var i = 0; i < 100; i++)
        {
            var page = await client.ReadInspectorAsync(session, project, cursor, query);
            events.AddRange(page.GetProperty("events").EnumerateArray().Select(e => e.Clone()));
            cursor = page.GetProperty("cursor").GetString()!;
            if (page.GetProperty("caught_up").GetBoolean())
            {
                return (events, cursor);
            }
        }

        throw new InvalidOperationException("The inspector never caught up.");
    }

    /// <summary>The types of the events, in order.</summary>
    public static List<string> TypesOf(IEnumerable<JsonElement> events) => [.. events.Select(e => e.GetProperty("type").GetString()!)];

    /// <summary>The <c>realtime_inspector.opened</c> audit rows of a project: actor ID, target and diff, oldest first.</summary>
    public static async Task<List<(string ActorId, string TargetType, string TargetId, JsonElement Diff)>> InspectorAuditsAsync(string owner, string project)
    {
        await using var connection = new Npgsql.NpgsqlConnection(owner);
        await connection.OpenAsync(Cancel);
        await using var command = new Npgsql.NpgsqlCommand(
            "SELECT actor_id::text, target_type, target_id, diff::text FROM core.audit_events WHERE action = 'realtime_inspector.opened' AND project_id = $1 ORDER BY occurred_at, id",
            connection);
        command.Parameters.AddWithValue(ProjectId.Parse(project, null).Value);
        var rows = new List<(string, string, string, JsonElement)>();
        await using var reader = await command.ExecuteReaderAsync(Cancel);
        while (await reader.ReadAsync(Cancel))
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), JsonDocument.Parse(reader.GetString(3)).RootElement.Clone()));
        }

        return rows;
    }

    /// <summary>A cursor the server would sign for an account at a position of the test's choosing.</summary>
    public static string ForgeCursor(this OrvanoAppFactory host, string project, string accountId, long position, DateTimeOffset issuedAt, DateTimeOffset openedAt)
    {
        var hash = host.Services.GetRequiredService<IKeyedHash>();
        var binding = InspectorCursor.Binding(ProjectId.Parse(project, null), new Actor(ActorType.Account, AccountId.Parse(accountId, null).Value, null));
        return InspectorCursor.Issue(hash, binding, new InspectorPoint(position, issuedAt, openedAt));
    }
}
