using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Logs;
using Orvano.Modules.Logs.Partitions;
using Orvano.Modules.Logs.Writing;

namespace Orvano.UnitTests;

/// <summary>The one class that measures this process's memory, so it runs with no other test beside it.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MeasuresMemory
{
    public const string Name = "Measures memory";
}

/// <summary>The tenant log writer with nothing to write (spec 0065, AC-8).</summary>
[Collection(MeasuresMemory.Name)]
public sealed class TenantLogWriterUnitTests
{
    private const int Intervals = 50_000;

    [Fact]
    public async Task An_idle_writer_keeps_nothing_per_flush_interval() // covers: AC-8
    {
        var options = Options.Create(new LogsOptions());
        var clock = new HurriedClock();
        var readiness = new DatabaseReadiness();
        readiness.MarkReady();
        using var meters = new Meters();
        var metrics = new LogsMetrics(meters);
        var buffer = new TenantLogBuffer(options, new ProjectLogLimits(options), metrics, clock);
        await using var database = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1");
        using var writer = new TenantLogWriter(buffer, database, readiness, new LogPartitions(null!, options, clock, NullLogger<LogPartitions>.Instance),
            options, metrics, clock, NullLogger<TenantLogWriter>.Instance);

        await writer.StartAsync(TestContext.Current.CancellationToken);
        await clock.PassAsync(1_000);
        var before = GC.GetTotalMemory(forceFullCollection: true);
        await clock.PassAsync(Intervals);
        var kept = GC.GetTotalMemory(forceFullCollection: true) - before;
        await writer.StopAsync(TestContext.Current.CancellationToken);

        // One waiting reader left behind per interval would keep over 30 MB here.
        Assert.True(kept < 10_000_000, $"The writer kept {kept} bytes over {Intervals} idle intervals.");
    }

    /// <summary>A clock whose every timer falls due at once, and that counts them.</summary>
    private sealed class HurriedClock : TimeProvider
    {
        private int _timers;

        public async Task PassAsync(int timers)
        {
            var until = Volatile.Read(ref _timers) + timers;
            while (Volatile.Read(ref _timers) < until)
            {
                await Task.Delay(5, TestContext.Current.CancellationToken);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref _timers);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new Fired();
        }

        private sealed class Fired : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class Meters : IMeterFactory
    {
        private readonly List<Meter> _meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options);
            _meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in _meters)
            {
                meter.Dispose();
            }
        }
    }
}
