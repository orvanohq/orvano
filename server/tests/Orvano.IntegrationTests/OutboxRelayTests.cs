using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Events;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The relay keeps one total order with no gaps and never skips a late commit (spec 0008, AC-2), and the delivered
/// envelope carries the resource and the actor (AC-3).
/// </summary>
public sealed class OutboxRelayTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Consumer = ProbeConsumer.ConsumerName;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Events_of_one_transaction_keep_their_write_order_across_batches_and_leave_the_outbox_once()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner, settings: new Dictionary<string, string> { ["Events:RelayBatchSize"] = "2" }).StartAsync(Cancel);
        await factory.Consumers().RunConsumerOnceAsync(Consumer, Cancel);

        await factory.WriteNotesAsync(Cancel, "first", "second", "third");
        Assert.Equal(3, await factory.Relay().RelayOnceAsync(Cancel));
        Assert.Equal(0, await factory.Relay().RelayOnceAsync(Cancel));

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
        Assert.Equal(["1:first", "2:second", "3:third"], await ColumnAsync(owner, "SELECT position || ':' || (payload->>'note') FROM core.events ORDER BY position", Cancel));
        Assert.Equal(3L, await ScalarAsync<long>(owner, "SELECT last_position FROM core.event_log_state", Cancel));

        Assert.Equal(ConsumerRound.Handled, await factory.Consumers().RunConsumerOnceAsync(Consumer, Cancel));
        Assert.Equal([1L, 2L, 3L], factory.Probe().Positions(Consumer));
    }

    [Fact]
    public async Task An_event_whose_transaction_commits_late_gets_the_next_position_and_is_never_skipped()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner).StartAsync(Cancel);
        await factory.Consumers().RunConsumerOnceAsync(Consumer, Cancel);

        // A writes and stays open.
        await using var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        await using var connection = await scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
        await using var a = await connection.BeginTransactionAsync(Cancel);
        await scope.ServiceProvider.GetRequiredService<IOutboxWriter>().WriteAsync(connection, a, PipelineProbes.Noted, null, null, null, new ProbeNote("A"), DateTimeOffset.UtcNow, Cancel);

        // B writes after A and commits first.
        await factory.WriteNotesAsync(Cancel, "B");
        Assert.Equal(1, await factory.Relay().RelayOnceAsync(Cancel));
        await factory.Consumers().RunConsumerOnceAsync(Consumer, Cancel);

        await scope.ServiceProvider.GetRequiredService<ChangeCommitter>().CommitAsync(a, Cancel);
        Assert.Equal(1, await factory.Relay().RelayOnceAsync(Cancel));
        await factory.Consumers().RunConsumerOnceAsync(Consumer, Cancel);

        var seen = factory.Probe().Seen[Consumer].ToList();
        Assert.Equal([1L, 2L], seen.Select(e => e.Position));
        Assert.Equal(["B", "A"], seen.Select(e => e.Event.Payload.GetProperty("note").GetString()));
    }

    [Fact]
    public async Task A_delivered_event_names_its_resource_and_actor_and_matches_the_catalog_envelope()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner).StartAsync(Cancel);
        await factory.Consumers().RunConsumerOnceAsync(Consumer, Cancel);
        var user = new Actor(ActorType.User, Guid.CreateVersion7(), "someone");

        await factory.WriteEventsAsync(user, Cancel, (PipelineProbes.RowCreated, "posts", "row"));
        await factory.WriteEventsAsync(Actor.System, Cancel, (PipelineProbes.Noted, null, "note"));
        await factory.Relay().RelayOnceAsync(Cancel);
        await factory.Consumers().RunConsumerOnceAsync(Consumer, Cancel);

        var (row, note) = (factory.Probe().Seen[Consumer].First().Event, factory.Probe().Seen[Consumer].Last().Event);
        Assert.Equal("posts", row.Resource);
        Assert.Equal("probe.posts.created", EventTopic.Of(row.Type, row.Resource));
        Assert.Equal(new EventActor(ActorType.User, Orvano.Wire.Ids.UserId.From(user.Id!.Value).ToString()), row.Actor);
        Assert.Null(note.Resource);
        Assert.Equal("probe.noted", EventTopic.Of(note.Type, note.Resource));
        Assert.Equal(new EventActor(ActorType.System, null), note.Actor);

        // Each delivered envelope validates against the envelope schema the instance serves.
        var catalog = await factory.CreateClient().GetFromJsonAsync<JsonObject>("/v1/contract/events", Cancel);
        foreach (var envelope in new[] { row, note })
        {
            var json = JsonNode.Parse(JsonSerializer.Serialize(envelope, OrvanoJsonContext.Default.EventEnvelope));
            Assert.Null(SchemaValidator.Validate(catalog!, catalog!["envelope"], json));
        }
    }

    [Fact]
    public async Task The_writer_requires_a_resource_exactly_when_the_definition_names_a_noun()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner).StartAsync(Cancel);

        await Assert.ThrowsAsync<ArgumentException>(() => factory.WriteEventsAsync(Actor.System, Cancel, (PipelineProbes.Noted, "posts", "x")));
        await Assert.ThrowsAsync<ArgumentException>(() => factory.WriteEventsAsync(Actor.System, Cancel, (PipelineProbes.RowCreated, null, "x")));
        await Assert.ThrowsAsync<ArgumentException>(() => factory.WriteEventsAsync(Actor.System, Cancel, (PipelineProbes.RowCreated, "Not Valid", "x")));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));

        // The database check is the second wall.
        await AssertPostgresErrorAsync("23514", () => ExecuteAsync(owner,
            "INSERT INTO core.outbox_events (id, type, resource, actor_type, payload, occurred_at) VALUES (gen_random_uuid(), 'x.y.z', 'BAD NAME', 'system', '{}', now())", Cancel));
    }
}
