using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Orvano.Infrastructure.Pipeline;
using Orvano.Wire;
using Orvano.Wire.Events;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The thread of spec 0008: one committed change travels from the outbox through the log and a consumer into a job that
/// runs, with the real worker on (AC-2, AC-4, AC-8), and the meter reports each instrument (AC-17).
/// </summary>
public sealed class PipelineThreadTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static readonly TimeSpan Within = TimeSpan.FromSeconds(15);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_created_project_reaches_a_consumer_whose_job_runs_and_leaves_nothing_behind()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var instruments = new HashSet<string>(StringComparer.Ordinal);
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == PipelineMetrics.MeterName)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, _, _) => { lock (instruments) { instruments.Add(instrument.Name); } });
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) => { lock (instruments) { instruments.Add(instrument.Name); } });
        listener.Start();

        // The Auth module's signing key consumer would add its own job and event for the project; this test follows one event.
        await using var factory = await PipelineTestHost.Create(owner, withPipeline: true, configure: services => services.Remove(services.Single(d =>
            d.ImplementationInstance is Orvano.Infrastructure.Events.EventConsumerRegistration r && r.ConsumerType == typeof(Orvano.Modules.Auth.SigningKeys.AuthProjectsConsumer)))).StartAsync(Cancel);
        var probe = factory.Probe();
        probe.EnqueueWork = true;

        var organization = await SeedOrganizationAsync(owner, Cancel);
        var project = await CreatedProjectAsync(factory.Services, organization, "Thread", Cancel);

        await PipelineTestHost.WaitUntilAsync(() => probe.Runs.Any(r => r.Payload.Label == ProjectCreated.Type), Within, "the probe.work job to run");
        await PipelineTestHost.WaitUntilAsync(async () => await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs", Cancel) == 0, Within, "the finished job to be deleted");

        var delivered = Assert.Single(probe.Seen[ProbeConsumer.ConsumerName]);
        Assert.Equal(1, delivered.Position);
        Assert.Equal(ProjectCreated.Type, delivered.Event.Type);
        Assert.Equal(project, delivered.Event.ProjectId);
        Assert.Equal(ActorType.Account, delivered.Event.Actor.Type);
        Assert.StartsWith("acc_", delivered.Event.Actor.Id, StringComparison.Ordinal);

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
        Assert.Equal(["1"], await ColumnAsync(owner, "SELECT position FROM core.events", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT last_position FROM core.event_log_state", Cancel));

        var run = Assert.Single(probe.Runs);
        Assert.Equal(1, run.Attempt);
        Assert.Null(run.ProjectId);
        Assert.Equal(ActorType.System, Assert.Single(probe.Contexts).ActorType);

        // The gauges are read on collection.
        await factory.Jobs().RefreshGaugesOnceAsync(Cancel);
        listener.RecordObservableInstruments();
        lock (instruments)
        {
            Assert.Superset(
                new HashSet<string>(["orvano.events.relayed", "orvano.events.delivered", "orvano.events.consumer_lag", "orvano.jobs.enqueued", "orvano.jobs.finished", "orvano.jobs.duration", "orvano.jobs.ready", "orvano.jobs.oldest_ready_age", "orvano.jobs.dead"]),
                instruments);
        }
    }

    [Fact]
    public async Task Contract_mode_and_a_test_host_start_no_pipeline_service()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner).StartAsync(Cancel);

        await factory.WriteNotesAsync(Cancel, "left alone");
        await Task.Delay(TimeSpan.FromSeconds(2), Cancel);

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
        Assert.DoesNotContain(factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), s => s.GetType().Name == "PipelineHost");
    }
}
