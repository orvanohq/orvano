using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Realtime.Connections;
using Orvano.Modules.Realtime.Resume;
using Orvano.Wire.Ids;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0046: the resume exchange on a test socket, and cursors made with the host's own key.</summary>
internal static class ResumeTestSupport
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>The <c>cursor</c> of a <c>ready</c>, <c>event</c>, <c>pong</c> or <c>resumed</c> message.</summary>
    public static string Cursor(this JsonElement message)
    {
        var cursor = message.GetProperty("cursor").GetString()!;
        Assert.Matches("^rsm_[A-Za-z0-9_-]{55}$", cursor);
        return cursor;
    }

    /// <summary>Sends <c>resume</c> with entries of <c>(id, channel)</c> and expects one <c>subscribed</c> per entry.</summary>
    public static async Task ResumeAsync(this RealtimeClient client, string cursor, params (string Id, string Channel)[] entries)
    {
        await client.SendAsync(new { type = "resume", cursor, subscriptions = entries.Select(e => new { id = e.Id, channel = e.Channel }).ToArray() });
        foreach (var (id, _) in entries)
        {
            var subscribed = await client.ExpectAsync("subscribed");
            Assert.Equal(id, subscribed.GetProperty("id").GetString());
        }
    }

    /// <summary>Expects <c>resumed</c> with the reason (null: complete) and the replayed count, and answers its cursor.</summary>
    public static async Task<string> ExpectResumedAsync(this RealtimeClient client, string? reason, int replayed = 0)
    {
        var resumed = await client.ExpectAsync("resumed");
        Assert.Equal((reason is null, reason, replayed), (resumed.GetProperty("complete").GetBoolean(),
            resumed.GetProperty("reason").ValueKind == JsonValueKind.Null ? null : resumed.GetProperty("reason").GetString(),
            resumed.GetProperty("replayed").GetInt32()));
        return resumed.Cursor();
    }

    /// <summary>The next event's row title.</summary>
    public static async Task<string?> ExpectTitleAsync(this RealtimeClient client)
    {
        var (_, message) = await client.ExpectEventAsync();
        return message.GetProperty("data").GetProperty("row").TryGetProperty("title", out var title) ? title.GetString() : null;
    }

    /// <summary>A guest cursor of <paramref name="project"/>, signed with the host's own key: only tests can make one.</summary>
    public static string GuestCursor(this OrvanoAppFactory host, string project, long position, DateTimeOffset issuedAt) =>
        ResumeCursor.Issue(host.Services.GetRequiredService<IKeyedHash>(), ResumeCursor.Binding(ProjectId.Parse(project, null), ConnectionCaller.Guest), position, issuedAt);

    /// <summary>The event log's head.</summary>
    public static Task<long> HeadAsync(this OrvanoAppFactory host) => host.Services.GetRequiredService<IEventLog>().GetHeadAsync(Cancel);

    /// <summary>Moves the outbox into the log without dispatching, so the events wait for the dispatcher.</summary>
    public static Task RelayOnlyAsync(this OrvanoAppFactory host) => host.Services.GetRequiredService<OutboxRelayService>().RelayOnceAsync(Cancel);
}
