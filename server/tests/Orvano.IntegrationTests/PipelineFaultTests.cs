using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Pipeline;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// No single error ends a loop of the pipeline for good or in silence (spec 0008, "Errors in a loop"): a loop that meets an
/// unexpected error logs it, waits and goes on, and a service that ended all the same is logged and starts again.
/// </summary>
public sealed class PipelineFaultTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly TimeSpan Within = TimeSpan.FromSeconds(30);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Consumers_go_on_after_the_database_was_read_only_for_a_while()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var fast = new Dictionary<string, string> { ["Events:PollInterval"] = "00:00:00.1" };
        await using var factory = await PipelineTestHost.Create(owner, withPipeline: true, settings: fast).StartAsync(Cancel);
        var probe = factory.Probe();
        await factory.WriteNotesAsync(Cancel, "before");
        await PipelineTestHost.WaitUntilAsync(
            async () => await ScalarAsync<long>(owner, "SELECT count(*) FROM core.event_cursors", Cancel) >= 4 && await ScalarAsync<long>(owner, "SELECT count(*) FROM core.events", Cancel) == 1,
            Within, "the pipeline to run");

        // A failover to a node that only reads, or a managed server that turns writes off on a full disk: every statement
        // that locks a row answers 25006, which is not a lost connection.
        await SetReadOnlyAsync(owner, readOnly: true);
        await Task.Delay(TimeSpan.FromSeconds(3), Cancel);
        await SetReadOnlyAsync(owner, readOnly: false);

        // The write below is the test's own. It can get a pooled connection the switch just cut, so it tries again, as any
        // client would after a failover.
        await WriteOnceReachableAsync(factory, "after");
        await PipelineTestHost.WaitUntilAsync(
            () => new[] { ProbeConsumer.ConsumerName, "probe_second", "probe_third" }.All(n => probe.Seen.TryGetValue(n, out var seen) && seen.Any(e => e.Position == 2)),
            Within, "every consumer to see the event written after the outage");

        // Each consumer said so, and the wait between its tries grew: far fewer lines than polls.
        var failures = factory.Logs.Entries.Where(e => e.Level == LogLevel.Error && e.Message.Contains("the event consumer probe_second failed", StringComparison.Ordinal)).ToList();
        Assert.InRange(failures.Count, 1, 8);
    }

    [Fact]
    public async Task A_service_that_ends_on_an_error_is_logged_and_starts_again()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var signals = new FailOnceSignals();
        await using var factory = await PipelineTestHost.Create(owner, withPipeline: true, signals: signals).StartAsync(Cancel);
        var probe = factory.Probe();

        await factory.EnqueueAsync(PipelineProbes.Work, "after the error", Cancel);
        await factory.WriteNotesAsync(Cancel, "moved");

        await PipelineTestHost.WaitUntilAsync(() => probe.Runs.Any(r => r.Payload.Label == "after the error"), Within, "the job runner to start again");
        await PipelineTestHost.WaitUntilAsync(async () => await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel) == 0, Within, "the relay to start again");
        await PipelineTestHost.WaitUntilAsync(async () => await ScalarAsync<long>(owner, "SELECT count(*) FROM core.schedules", Cancel) > 0, Within, "the scheduler to start again");
        foreach (var service in new[] { "OutboxRelayService", "JobRunnerService", "SchedulerService" })
        {
            Assert.Single(factory.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains($"The pipeline service {service} ended", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_stop_that_comes_after_the_host_was_disposed_ends_quietly()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner, withPipeline: true).StartAsync(Cancel);
        var pipeline = factory.Services.GetServices<IHostedService>().OfType<PipelineHost>().Single();

        // Two callers can stop one host at once, and the first to finish disposes it under the other.
        pipeline.Dispose();
        await pipeline.StopAsync(Cancel);
        pipeline.Dispose();
    }

    [Fact]
    public async Task A_failure_counts_on_top_of_one_another_instance_recorded_meanwhile()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner, clock: new ManualClock()).StartAsync(Cancel);
        var probe = factory.Probe();
        const string Name = "probe_second";
        await factory.Consumers().RunConsumerOnceAsync(Name, Cancel);
        await factory.WriteNotesAsync(Cancel, "poison");
        await factory.Relay().RelayOnceAsync(Cancel);
        probe.FailWhen = (consumer, _) => consumer == Name;
        Assert.Equal(ConsumerRound.Failed, await factory.Consumers().RunConsumerOnceAsync(Name, Cancel));   // the batch

        // The metric is counted after the failed round's transaction ended and before its failure is recorded: the moment in
        // which another instance can run the same event, fail and record it.
        var mine = new AsyncLocal<bool>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == PipelineMetrics.MeterName && instrument.Name == "orvano.events.handler_failures")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) =>
        {
            if (mine.Value)
            {
                using var connection = new NpgsqlConnection(owner);
                connection.Open();
                using var other = new NpgsqlCommand("UPDATE core.event_cursors SET attempts = attempts + 1, single_until = 9 WHERE consumer = 'probe_second'", connection);
                other.ExecuteNonQuery();
            }
        });
        listener.Start();

        mine.Value = true;
        Assert.Equal(ConsumerRound.Failed, await factory.Consumers().RunConsumerOnceAsync(Name, Cancel));
        mine.Value = false;

        Assert.Equal("2|9", await ScalarAsync<string>(owner, "SELECT attempts || '|' || single_until FROM core.event_cursors WHERE consumer = $1", Cancel, Name));
    }

    private static async Task WriteOnceReachableAsync(OrvanoAppFactory factory, string note)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await factory.WriteNotesAsync(Cancel, note);
                return;
            }
            catch (NpgsqlException) when (attempt < 20)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), Cancel);
            }
        }
    }

    private async Task SetReadOnlyAsync(string owner, bool readOnly)
    {
        var database = new NpgsqlConnectionStringBuilder(owner).Database;
        await using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(postgres.SuperuserFor(owner)) { Pooling = false }.ConnectionString);
        await connection.OpenAsync(Cancel);

        // One statement at a time: the first counts for the next transaction only.
        foreach (var sql in new[]
        {
            "SET default_transaction_read_only = off",
            $"ALTER DATABASE \"{database}\" SET default_transaction_read_only = {(readOnly ? "on" : "off")}",
            "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()",
        })
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(Cancel);
        }
    }

    /// <summary>The real signals, whose generation throws the first time each of the relay, the job runner and the scheduler asks.</summary>
    private sealed class FailOnceSignals : IPipelineSignals
    {
        private readonly PipelineSignals _inner = new();
        private readonly ConcurrentDictionary<PipelineSignal, bool> _failed = new();

        public long Generation(PipelineSignal signal) =>
            signal != PipelineSignal.Events && _failed.TryAdd(signal, true)
                ? throw new IOException("The probe signal fails on purpose.")
                : _inner.Generation(signal);

        public void Pulse(PipelineSignal signal) => _inner.Pulse(signal);

        public Task<long> WaitAsync(PipelineSignal signal, long seenGeneration, TimeSpan timeout, CancellationToken cancellationToken) =>
            _inner.WaitAsync(signal, seenGeneration, timeout, cancellationToken);
    }
}
