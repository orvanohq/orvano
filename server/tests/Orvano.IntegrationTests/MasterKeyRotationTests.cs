using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Orvano.Infrastructure.Secrets;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.SecretsTestHelpers;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Rotating the master key: the rewrap job, its restarts and damaged rows, and the status (spec 0009, AC-7, AC-13).</summary>
public sealed class MasterKeyRotationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Dictionary<string, string> Rotating(string current, string? previous) =>
        new(Keys(current, previous)) { ["Secrets:RewrapBatchSize"] = "1" };

    private static string IdOf(string key) => MasterKeyMaterial.IdOf(Convert.FromBase64String(key));

    // Three projects and the instance under key A; returns each scope with its protected value.
    private static async Task<List<(SecretScope Scope, byte[] Bytes)>> SeedAsync(string owner, string a)
    {
        await using var host = await PipelineTestHost.Create(owner, settings: Keys(a)).StartAsync(Cancel);
        var seeded = new List<(SecretScope, byte[])>();
        foreach (var scope in new[] { SecretScope.Instance, SecretScope.ForProject(ProjectId.New()), SecretScope.ForProject(ProjectId.New()), SecretScope.ForProject(ProjectId.New()) })
        {
            seeded.Add((scope, await host.ProtectAsync(scope, $"value of {scope}")));
        }

        return seeded;
    }

    [Fact]
    public async Task The_rewrap_job_moves_every_key_to_the_new_master_key_and_old_values_still_open()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var superuser = postgres.SuperuserFor(owner);
        var (a, b) = (OrvanoAppFactory.NewMasterKey(), OrvanoAppFactory.NewMasterKey());
        var seeded = await SeedAsync(owner, a);
        var before = await ColumnAsync(superuser, "SELECT encode(wrapped_key, 'hex') FROM core.data_keys ORDER BY id", Cancel);

        using var meter = new SecretsMeterRecorder();
        await using var host = await PipelineTestHost.Create(owner, settings: Rotating(b, a)).StartAsync(Cancel);
        Task<SecretKeyStatus> StatusAsync(CancellationToken ct) => host.InScopeAsync(services => services.GetRequiredService<ISecretKeys>().GetStatusAsync(ct));
        Assert.Equal(new SecretKeyStatus(IdOf(b), 4, [new MasterKeyUse(IdOf(a), 4)]), await StatusAsync(Cancel), new StatusComparer());
        Assert.Equal(1L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.jobs WHERE kind = 'secrets.rewrap' AND state = 'queued'", Cancel));

        // Between batches, protect and unprotect keep working and the status shows the progress.
        var during = new ConcurrentQueue<long>();
        host.Services.GetRequiredService<RewrapJobHooks>().AfterBatch = async (_, ct) =>
        {
            var scope = SecretScope.ForProject(ProjectId.New());
            Assert.Equal("between batches", await host.UnprotectAsync(scope, await host.ProtectAsync(scope, "between batches")));
            Assert.Equal($"value of {seeded[0].Scope}", await host.UnprotectAsync(seeded[0].Scope, seeded[0].Bytes));
            during.Enqueue((await StatusAsync(ct)).PreviousMasterKeys[0].DataKeys);
        };
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal([3L, 2L, 1L, 0L], during);
        // The four seeded keys were rewrapped; the four made between batches were wrapped by B from the start.
        Assert.Equal(0L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.data_keys WHERE master_key_id <> $1", Cancel, IdOf(b)));
        Assert.Equal(4L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.data_keys WHERE rewrapped_at IS NOT NULL", Cancel));
        Assert.Equal(4L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.audit_events WHERE action = 'data_key.rewrapped' AND actor_type = 'system'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.jobs WHERE kind = 'secrets.rewrap'", Cancel));
        Assert.Empty(before.Intersect(await ColumnAsync(superuser, "SELECT encode(wrapped_key, 'hex') FROM core.data_keys ORDER BY id", Cancel)));
        foreach (var (scope, bytes) in seeded)
        {
            Assert.Equal($"value of {scope}", await host.UnprotectAsync(scope, bytes));
        }

        Assert.Contains(host.Logs.Entries, e => e.Level == LogLevel.Information && e.Message == $"Master key rotation finished: 4 data keys now use master key {IdOf(b)}. These previous master keys can be removed: {IdOf(a)}.");
        Assert.Equal(new SecretKeyStatus(IdOf(b), 8, [new MasterKeyUse(IdOf(a), 0)]), await StatusAsync(Cancel), new StatusComparer());

        // The meter saw every instrument.
        Assert.Contains(meter.Seen, s => s == "orvano.secrets.operations:protect:ok");
        Assert.Contains(meter.Seen, s => s == "orvano.secrets.operations:unprotect:ok");
        Assert.Contains(meter.Seen, s => s == "orvano.secrets.data_keys.created:project");
        Assert.Contains(meter.Seen, s => s == "orvano.secrets.data_keys.rewrapped");
        meter.Observe();
        Assert.Contains(meter.Seen, s => s == "orvano.secrets.data_keys.stale=0");
    }

    // covers: AC-7 (value sourcing "Rewrap, times, actor"): each row's rewrapped_at is its own audit row's occurred_at, by the system.
    [Fact]
    public async Task Each_rewrapped_row_and_its_audit_row_share_one_time_and_the_system_actor()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var superuser = postgres.SuperuserFor(owner);
        var (a, b) = (OrvanoAppFactory.NewMasterKey(), OrvanoAppFactory.NewMasterKey());
        await SeedAsync(owner, a);

        await using (var host = await PipelineTestHost.Create(owner, settings: Rotating(b, a)).StartAsync(Cancel))
        {
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        Assert.Equal(4L, await ScalarAsync<long>(superuser, """
            SELECT count(*) FROM core.data_keys d
            JOIN core.audit_events e ON e.action = 'data_key.rewrapped' AND e.target_id = d.id::text
            WHERE e.occurred_at = d.rewrapped_at AND e.actor_type = 'system'
            """, Cancel));
    }

    [Fact]
    public async Task After_the_rotation_a_start_with_only_the_new_key_succeeds_and_a_kept_old_key_is_reported_as_removable()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var (a, b) = (OrvanoAppFactory.NewMasterKey(), OrvanoAppFactory.NewMasterKey());
        var seeded = await SeedAsync(owner, a);
        await using (var rotating = await PipelineTestHost.Create(owner, settings: Rotating(b, a)).StartAsync(Cancel))
        {
            await rotating.Jobs().RunJobsOnceAsync(Cancel);
        }

        await using (var kept = await PipelineTestHost.Create(owner, settings: Rotating(b, a)).StartAsync(Cancel))
        {
            Assert.Contains(kept.Logs.Entries, e => e.Level == LogLevel.Warning && e.Message == $"Previous master key {IdOf(a)} is no longer needed. Remove it from Secrets:PreviousMasterKeys.");
        }

        await using var only = await PipelineTestHost.Create(owner, settings: Keys(b)).StartAsync(Cancel);
        Assert.DoesNotContain(only.Logs.Entries, e => e.Category.StartsWith("Orvano.Infrastructure.Secrets", StringComparison.Ordinal) && e.Level >= LogLevel.Warning);
        Assert.Equal($"value of {seeded[1].Scope}", await only.UnprotectAsync(seeded[1].Scope, seeded[1].Bytes));
    }

    [Fact]
    public async Task A_job_stopped_part_way_finishes_on_the_next_host()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var superuser = postgres.SuperuserFor(owner);
        var (a, b) = (OrvanoAppFactory.NewMasterKey(), OrvanoAppFactory.NewMasterKey());
        var seeded = await SeedAsync(owner, a);

        await using (var first = await PipelineTestHost.Create(owner, settings: Rotating(b, a)).StartAsync(Cancel))
        {
            first.Services.GetRequiredService<RewrapJobHooks>().AfterBatch = (_, _) => throw new OperationCanceledException("The process stops here.");
            await first.Jobs().RunJobsOnceAsync(Cancel);
        }

        Assert.Equal(3L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.data_keys WHERE master_key_id = $1", Cancel, IdOf(a)));

        // As a killed process leaves it: running, with a lease that has run out.
        await ExecuteAsync(superuser, """
            UPDATE core.jobs SET state = 'running', locked_by = gen_random_uuid(), lock_token = gen_random_uuid(),
              locked_until = now() - interval '1 minute', run_at = now() - interval '1 minute'
            WHERE kind = 'secrets.rewrap'
            """, Cancel);

        await using var second = await PipelineTestHost.Create(owner, settings: Rotating(b, a)).StartAsync(Cancel);
        Assert.Equal(1, await second.Jobs().ReapOnceAsync(Cancel));
        await ExecuteAsync(superuser, "UPDATE core.jobs SET run_at = now() - interval '1 second' WHERE kind = 'secrets.rewrap'", Cancel);
        await second.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(0L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.data_keys WHERE master_key_id <> $1", Cancel, IdOf(b)));
        Assert.Equal(4L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.audit_events WHERE action = 'data_key.rewrapped'", Cancel));
        foreach (var (scope, bytes) in seeded)
        {
            Assert.Equal($"value of {scope}", await second.UnprotectAsync(scope, bytes));
        }
    }

    [Fact]
    public async Task A_damaged_row_is_logged_and_skipped_and_the_job_finishes_without_looping()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var superuser = postgres.SuperuserFor(owner);
        var (a, b) = (OrvanoAppFactory.NewMasterKey(), OrvanoAppFactory.NewMasterKey());
        var seeded = await SeedAsync(owner, a);
        var damaged = await ScalarAsync<Guid>(superuser, "SELECT id FROM core.data_keys WHERE project_id = $1", Cancel, seeded[2].Scope.ProjectId!.Value.Value);
        await ExecuteAsync(superuser, "UPDATE core.data_keys SET wrapped_key = set_byte(wrapped_key, 40, get_byte(wrapped_key, 40) # 1) WHERE id = $1", Cancel, damaged);

        await using var host = await PipelineTestHost.Create(owner, settings: Rotating(b, a)).StartAsync(Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal([IdOf(a)], await ColumnAsync(superuser, "SELECT master_key_id FROM core.data_keys WHERE id = $1", Cancel, damaged));
        Assert.Equal(3L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.data_keys WHERE master_key_id = $1", Cancel, IdOf(b)));
        Assert.Equal(0L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.jobs WHERE kind = 'secrets.rewrap'", Cancel));
        Assert.Contains(host.Logs.Entries, e => e.Level == LogLevel.Error && e.Message == $"Master key rotation finished with 1 damaged data keys: {damaged:D}. Keep the previous master keys until they are dealt with.");
        Assert.Contains(host.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.StartsWith($"Data key {damaged} could not be rewrapped", StringComparison.Ordinal));
        Assert.Equal($"value of {seeded[1].Scope}", await host.UnprotectAsync(seeded[1].Scope, seeded[1].Bytes));
    }

    [Fact]
    public async Task A_locked_row_is_retried_even_when_a_damaged_one_was_deleted_meanwhile()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var superuser = postgres.SuperuserFor(owner);
        var (a, b) = (OrvanoAppFactory.NewMasterKey(), OrvanoAppFactory.NewMasterKey());
        await SeedAsync(owner, a);
        var ids = (await ColumnAsync(superuser, "SELECT id::text FROM core.data_keys ORDER BY id", Cancel)).Select(id => Guid.Parse(id!)).ToList();
        var (damaged, locked) = (ids[0], ids[^1]);
        await ExecuteAsync(superuser, "UPDATE core.data_keys SET wrapped_key = set_byte(wrapped_key, 40, get_byte(wrapped_key, 40) # 1) WHERE id = $1", Cancel, damaged);

        await using var host = await PipelineTestHost.Create(owner, settings: Rotating(b, a)).StartAsync(Cancel);
        var batches = 0;
        host.Services.GetRequiredService<RewrapJobHooks>().AfterBatch = async (_, ct) =>
        {
            if (batches++ == 0)
            {
                await ExecuteAsync(superuser, "DELETE FROM core.data_keys WHERE id = $1", ct, damaged);
            }
        };

        await using (var other = new NpgsqlConnection(superuser))
        {
            await other.OpenAsync(Cancel);
            await using var transaction = await other.BeginTransactionAsync(Cancel);
            await using var hold = new NpgsqlCommand("SELECT 1 FROM core.data_keys WHERE id = $1 FOR UPDATE", other, transaction);
            hold.Parameters.Add(new NpgsqlParameter { Value = locked });
            await hold.ExecuteScalarAsync(Cancel);
            await host.Jobs().RunJobsOnceAsync(Cancel);
            await transaction.RollbackAsync(Cancel);
        }

        // The job waits for its next try, and that one finishes the row.
        Assert.Equal("queued", await ScalarAsync<string>(superuser, "SELECT state FROM core.jobs WHERE kind = 'secrets.rewrap'", Cancel));
        await ExecuteAsync(superuser, "UPDATE core.jobs SET run_at = now() - interval '1 second' WHERE kind = 'secrets.rewrap'", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(0L, await ScalarAsync<long>(superuser, "SELECT count(*) FROM core.data_keys WHERE master_key_id <> $1", Cancel, IdOf(b)));
    }

    // Records the Orvano.Secrets instruments: "name:tag:tag" per measurement, and "name=value" for the gauge.
    private sealed class SecretsMeterRecorder : IDisposable
    {
        private readonly MeterListener _listener = new();

        public SecretsMeterRecorder()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == SecretsMetrics.MeterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                var parts = new List<string> { instrument.Name };
                foreach (var tag in tags)
                {
                    parts.Add($"{tag.Value}");
                }

                Seen.Enqueue(instrument is ObservableGauge<long> ? $"{instrument.Name}={value}" : string.Join(":", parts));
            });
            _listener.Start();
        }

        public ConcurrentQueue<string> Seen { get; } = new();

        public void Observe() => _listener.RecordObservableInstruments();

        public void Dispose() => _listener.Dispose();
    }

    private sealed class StatusComparer : IEqualityComparer<SecretKeyStatus>
    {
        public bool Equals(SecretKeyStatus? x, SecretKeyStatus? y) =>
            x is not null && y is not null && x.CurrentMasterKeyId == y.CurrentMasterKeyId && x.DataKeys == y.DataKeys && x.PreviousMasterKeys.SequenceEqual(y.PreviousMasterKeys);

        public int GetHashCode(SecretKeyStatus obj) => obj.CurrentMasterKeyId.GetHashCode(StringComparison.Ordinal);
    }
}
