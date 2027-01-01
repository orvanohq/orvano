using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Logs;
using Orvano.Modules.Logs.Partitions;
using Orvano.Modules.Logs.Writing;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The tenant log writer and its day partitions when the database is slow or refuses (spec 0065, AC-8, AC-10).</summary>
public sealed class LogWriterTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_stop_during_a_flush_still_stores_its_batch() // covers: AC-8
    {
        var (host, owner, _) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        var superuser = postgres.SuperuserFor(owner);
        var project = ProjectId.New();

        Task stopped;
        await using (var locker = new NpgsqlConnection(superuser))
        {
            await locker.OpenAsync(Cancel);
            await using var tx = await locker.BeginTransactionAsync(Cancel);
            await ExecuteInAsync(locker, tx, "LOCK TABLE logs.entries IN ACCESS EXCLUSIVE MODE");
            host.Services.GetRequiredService<ITenantLog>().Write(Entry(project, DateTimeOffset.UtcNow));
            await WaitForAsync(superuser, "SELECT count(*) FROM pg_locks WHERE relation = 'logs.entries'::regclass AND NOT granted");

            stopped = host.Services.GetRequiredService<TenantLogWriter>().StopAsync(Cancel);
            await Task.Delay(500, Cancel);
            await tx.RollbackAsync(Cancel);
        }

        await stopped.WaitAsync(TimeSpan.FromSeconds(30), Cancel);
        Assert.Equal(1L, await StoredAsync(superuser, project));
    }

    [Fact]
    public async Task A_failed_partition_repair_loses_only_the_entries_that_had_no_partition() // covers: AC-8, AC-10
    {
        var (host, owner, _) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        var superuser = postgres.SuperuserFor(owner);
        var (kept, lost) = (ProjectId.New(), ProjectId.New());
        var ahead = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(LogPartitions.DaysAhead);
        await ExecuteAsync(superuser, $"DROP TABLE logs.{LogPartitions.NameOf(ahead)}", Cancel);

        // A writer of the test's own, whose owner login cannot connect.
        var services = host.Services;
        using var meters = new Meters();
        var metrics = new LogsMetrics(meters);
        var (options, time) = (services.GetRequiredService<IOptions<LogsOptions>>(), services.GetRequiredService<TimeProvider>());
        var buffer = new TenantLogBuffer(options, new ProjectLogLimits(options), metrics, time);
        await using var refused = new OwnerDataSource(services.GetRequiredService<DatabaseLogins>(), 1, services.GetRequiredService<ILoggerFactory>(), c => c.Port = 1);
        using var writer = new TenantLogWriter(buffer, services.GetRequiredService<NpgsqlDataSource>(), services.GetRequiredService<DatabaseReadiness>(),
            new LogPartitions(refused, options, time, services.GetRequiredService<ILogger<LogPartitions>>()), options, metrics, time,
            services.GetRequiredService<ILogger<TenantLogWriter>>());
        long dropped = 0;
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (ReferenceEquals(instrument.Meter, metrics.Meter) && instrument.Name == "orvano.logs.entries.dropped")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref dropped, value));
        listener.Start();

        buffer.Write(Entry(kept, DateTimeOffset.UtcNow));
        buffer.Write(Entry(lost, new DateTimeOffset(ahead.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)));
        await writer.FlushNowAsync(Cancel);

        Assert.Equal(1L, await StoredAsync(superuser, kept));
        Assert.Equal(0L, await StoredAsync(superuser, lost));
        Assert.Equal(1, Interlocked.Read(ref dropped));
        Assert.DoesNotContain(host.Logs.Entries, e => e.Message.Contains(kept.ToString(), StringComparison.Ordinal));
        Assert.Contains(host.Logs.Entries, e => e.Message.Contains($"dropped 1 entries of project {lost}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_detach_left_pending_never_blocks_the_other_expired_days() // covers: AC-10
    {
        var (host, owner, _) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        var superuser = postgres.SuperuserFor(owner);
        var partitions = host.Services.GetRequiredService<LogPartitions>();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var (older, newer) = (today.AddDays(-10), today.AddDays(-9));

        // The newer day is the pending one: a reader holds the table, so its detach commits its first half and gives up.
        await AddDaysAsync(superuser, older, newer);
        await using (await ReadingAsync(superuser))
        {
            await using var connection = new NpgsqlConnection(superuser);
            await connection.OpenAsync(Cancel);
            await ExecuteInAsync(connection, null, "SET statement_timeout = '1s'");
            await Assert.ThrowsAsync<PostgresException>(() =>
                ExecuteInAsync(connection, null, $"ALTER TABLE logs.entries DETACH PARTITION logs.{LogPartitions.NameOf(newer)} CONCURRENTLY"));
        }

        Assert.Equal(1L, await PendingAsync(superuser));
        Assert.Equal(2, await partitions.DropExpiredAsync(Cancel));
        Assert.Equal(0L, await PendingAsync(superuser));

        // The run itself leaves the older day pending, and the newer one waits for the next run instead of failing this one.
        await AddDaysAsync(superuser, older, newer);
        await using (await ReadingAsync(superuser))
        {
            Assert.Equal(0, await partitions.DropExpiredAsync(Cancel));
        }

        Assert.Equal(1L, await PendingAsync(superuser));
        Assert.Equal(2, await partitions.DropExpiredAsync(Cancel));
    }

    private static TenantLogEntry Entry(ProjectId project, DateTimeOffset at) =>
        TenantLogEntry.Request(project, at, RequestId.New(), "GET", "/v1/x", "x.get", 200, 1, null, null, null);

    private static async Task AddDaysAsync(string superuser, params DateOnly[] days)
    {
        foreach (var day in days)
        {
            await ExecuteAsync(superuser, $"CREATE TABLE logs.{LogPartitions.NameOf(day)} PARTITION OF logs.entries FOR VALUES FROM ('{day:yyyy-MM-dd}') TO ('{day.AddDays(1):yyyy-MM-dd}')", Cancel);
        }
    }

    // An open transaction that has read the table, until disposed.
    private static async Task<NpgsqlConnection> ReadingAsync(string superuser)
    {
        var reader = new NpgsqlConnection(superuser);
        await reader.OpenAsync(Cancel);
        await ExecuteInAsync(reader, null, "BEGIN");
        await ExecuteInAsync(reader, null, "SELECT count(*) FROM logs.entries");
        return reader;
    }

    private static Task<long> PendingAsync(string superuser) =>
        ScalarAsync<long>(superuser, "SELECT count(*) FROM pg_inherits WHERE inhparent = 'logs.entries'::regclass AND inhdetachpending", Cancel);

    private static Task<long> StoredAsync(string superuser, ProjectId project) =>
        ScalarAsync<long>(superuser, "SELECT count(*) FROM logs.entries WHERE project_id = $1", Cancel, project.Value);

    private static async Task WaitForAsync(string superuser, string count)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (await ScalarAsync<long>(superuser, count, Cancel) == 0)
        {
            Assert.True(DateTime.UtcNow < until, "The writer never reached the locked table.");
            await Task.Delay(20, Cancel);
        }
    }

    private static async Task ExecuteInAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(Cancel);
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
