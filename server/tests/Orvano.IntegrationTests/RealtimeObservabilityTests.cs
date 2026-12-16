using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Orvano.Wire.Api;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0042, AC-18 and AC-20: the meter, the debug lines, and a socket that writes nothing.</summary>
public sealed class RealtimeObservabilityTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static readonly object AnyNotes = SetRules("notes", read: ["any"], create: ["users"]);

    // covers: AC-20 (the Orvano.Realtime instruments), AC-18 (debug open and close lines; no secret in a log line or a metric tag)
    [Fact]
    public async Task The_meter_and_the_debug_lines_report_connections_without_any_secret()
    {
        var measured = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name.StartsWith("orvano.realtime.", StringComparison.Ordinal))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.Start();

        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel,
            new Dictionary<string, string> { ["Logging:LogLevel:Orvano.Modules.Realtime"] = "Debug" });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var (_, watcher) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.DatabaseRead], "Watcher");
        await host.StartRealtimeAsync();

        var (asUser, _) = await host.SignedInAsync(project, user.AccessToken);
        var (asKey, _) = await host.SignedInAsync(project, watcher);
        await using (asUser)
        await using (asKey)
        {
            await asUser.SubscribeAsync("mine", "db.default.notes", new Dictionary<string, object> { ["title"] = "metric-filter-value" });
            await asKey.SubscribeAsync("all", "db.default.notes");
            await client.InsertAsync(key, project, "notes", new { title = "metric-row-value" });
            await host.DeliverAsync();
            await asKey.ExpectEventAsync();
            await asUser.ExpectNothingAsync();
            await asUser.SendAsync(new { type = "bogus" });
            await asUser.ExpectErrorAsync("realtime.message_invalid");
        }

        await host.WaitForConnectionsAsync(0);
        listener.RecordObservableInstruments();

        // Every instrument the spec names reported, with its kind or reason tag.
        Assert.Contains(measured, m => m.StartsWith("orvano.realtime.connections", StringComparison.Ordinal) && m.Contains("caller=user", StringComparison.Ordinal));
        Assert.Contains(measured, m => m.StartsWith("orvano.realtime.connections", StringComparison.Ordinal) && m.Contains("caller=api_key", StringComparison.Ordinal));
        Assert.Contains(measured, m => m.StartsWith("orvano.realtime.subscriptions", StringComparison.Ordinal) && m.Contains("channel=db", StringComparison.Ordinal));
        Assert.Contains(measured, m => m.StartsWith("orvano.realtime.events.delivered", StringComparison.Ordinal));
        Assert.Contains(measured, m => m.StartsWith("orvano.realtime.events.refused", StringComparison.Ordinal) && m.Contains("reason=filter", StringComparison.Ordinal));
        Assert.Contains(measured, m => m.StartsWith("orvano.realtime.closes", StringComparison.Ordinal));
        Assert.Contains(measured, m => m.StartsWith("orvano.realtime.dispatch.duration", StringComparison.Ordinal));
        Assert.Contains(measured, m => m.StartsWith("orvano.realtime.dispatch.lag", StringComparison.Ordinal));

        // The debug lines name the connection, the project and the close code, never the credential.
        var lines = host.Logs.Entries.Where(e => e.Category.StartsWith("Orvano.Modules.Realtime", StringComparison.Ordinal)).ToList();
        Assert.Contains(lines, e => e.Level == LogLevel.Debug && e.Message.Contains($"opened in {project} as user", StringComparison.Ordinal));
        Assert.Contains(lines, e => e.Level == LogLevel.Debug && e.Message.Contains($"opened in {project} as api_key", StringComparison.Ordinal));
        Assert.Contains(lines, e => e.Level == LogLevel.Debug && e.Message.Contains("closed with ", StringComparison.Ordinal));

        var everything = string.Join('\n', measured) + '\n' + string.Join('\n', host.Logs.Entries.Select(e => e.Message + " " + e.Exception));
        foreach (var secret in new[] { user.AccessToken, watcher, "metric-filter-value", "metric-row-value" })
        {
            Assert.DoesNotContain(secret, everything, StringComparison.Ordinal);
        }
    }

    // covers: AC-18 (nothing realtime does writes a table, an outbox event or an audit row; no key or agent touch)
    [Fact]
    public async Task A_socket_session_writes_no_row_event_audit_row_or_touch()
    {
        var (host, owner, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.NotesProjectAsync(admin, AnyNotes);
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var (keyBody, watcher) = await client.CreateKeyAsync(admin, project, Cancel, [ApiScopes.RealtimeRead, ApiScopes.DatabaseRead], "Watcher");
        var (agentBody, agent) = await client.IssueAgentTokenAsync(admin, project, Cancel, ["realtime.read", "database.read"]);
        await host.StartRealtimeAsync();

        var superuser = postgres.SuperuserFor(owner);
        const string Counts = """
            SELECT (SELECT count(*) FROM core.outbox_events) || '/' || (SELECT count(*) FROM core.events) || '/' ||
                   (SELECT count(*) FROM core.audit_events) || '/' || (SELECT count(*) FROM core.idempotency_keys) || '/' ||
                   (SELECT count(*) FROM core.jobs) || '/' || (SELECT count(*) FROM core.event_cursors) || '/' ||
                   coalesce((SELECT last_used_at::text FROM projects.api_keys WHERE id = $1), 'never') || '/' ||
                   coalesce((SELECT last_used_at::text FROM ai.agent_tokens WHERE id = $2), 'never')
            """;
        var before = await ScalarAsync<string>(superuser, Counts, Cancel, KeyUuid(keyBody), AgentUuid(agentBody));

        // Every kind of caller signs in, subscribes, renews, pings, is refused something and leaves.
        var (asUser, _) = await host.SignedInAsync(project, user.AccessToken);
        var (asKey, _) = await host.SignedInAsync(project, watcher);
        var (asAgent, _) = await host.SignedInAsync(project, agent);
        var (asGuest, _) = await host.SignedInAsync(project, null);
        await using (asUser)
        await using (asKey)
        await using (asAgent)
        await using (asGuest)
        {
            await asUser.SubscribeAsync("mine", "db.default.notes", new Dictionary<string, object> { ["title"] = "x" });
            await asUser.SubscribeAsync("me", "account");
            await asUser.SendAsync(new { type = "auth", token = user.AccessToken });
            await asUser.ExpectAsync("ready");
            await asKey.SubscribeAsync("all", "db.default.notes");
            await asAgent.SubscribeAsync("all", "db.default.notes");
            await asGuest.SubscribeAsync("all", "db.default.notes");
            await asGuest.SendAsync(new { type = "ping" });
            await asGuest.ExpectAsync("pong");
            await asGuest.SendAsync(new { type = "unsubscribe", id = "all" });
            await asGuest.ExpectAsync("unsubscribed");
            await host.DeliverAsync();
        }

        await using (var refused = await host.ConnectAsync(project))
        {
            await refused.SendAsync(new { type = "auth", token = "ork_" + new string('3', 48) });
            await refused.ExpectErrorAsync("api_key.invalid");
        }

        await host.WaitForConnectionsAsync(0);
        Assert.Equal(before, await ScalarAsync<string>(superuser, Counts, Cancel, KeyUuid(keyBody), AgentUuid(agentBody)));
    }

    private static Guid KeyUuid(System.Text.Json.JsonElement body) => Orvano.Wire.Ids.ApiKeyId.Parse(body.GetProperty("id").GetString()!, null).Value;

    private static Guid AgentUuid(System.Text.Json.JsonElement body) => Orvano.Wire.Ids.AgentTokenId.Parse(body.GetProperty("id").GetString()!, null).Value;
}
