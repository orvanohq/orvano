using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Api.Idempotency;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Scheduling;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The job queue and the scheduler commit with the caller's transaction at every commit point, and leave nothing behind
/// in a dry run (spec 0008, AC-1); jobs wait for their time, dedupe, and wait for a handler (AC-8).
/// </summary>
public sealed class JobQueueTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_job_and_a_schedule_roll_back_with_the_caller_and_need_its_open_transaction()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner).StartAsync(Cancel);
        await using var scope = Scope(factory, dryRun: false);
        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
        var scheduler = scope.ServiceProvider.GetRequiredService<IScheduler>();

        await using (var connection = await OpenAsync(scope))
        await using (var transaction = await connection.BeginTransactionAsync(Cancel))
        {
            await queue.EnqueueAsync(connection, transaction, PipelineProbes.Work, new ProbeJob("gone"), null, Cancel);
            await scheduler.UpsertAsync(connection, transaction, new ScheduleRequest<ProbeJob>("gone", "* * * * *", PipelineProbes.Work, new ProbeJob("gone")), Cancel);
            await transaction.RollbackAsync(Cancel);
        }

        Assert.Equal(0L, await CountAsync(owner, "core.jobs"));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.schedules WHERE source = 'data'", Cancel));

        await using var open = await OpenAsync(scope);
        await using var other = await (await OpenAsync(scope)).BeginTransactionAsync(Cancel);
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(open, null!, PipelineProbes.Work, new ProbeJob("x"), null, Cancel));
        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(open, other, PipelineProbes.Work, new ProbeJob("x"), null, Cancel));
        await Assert.ThrowsAsync<InvalidOperationException>(() => scheduler.UpsertAsync(open, null!, new ScheduleRequest<ProbeJob>("x", "* * * * *", PipelineProbes.Work, new ProbeJob("x")), Cancel));

        var stray = new JobDefinition<ProbeJob>("probe.work", PipelineProbeJson.Default.ProbeJob);
        await using var tx = await open.BeginTransactionAsync(Cancel);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => queue.EnqueueAsync(open, tx, stray, new ProbeJob("x"), null, Cancel));
        Assert.Contains("not registered", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_dry_run_leaves_no_job_no_schedule_and_no_pulse_at_any_commit_point()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var signals = new RecordingSignals();
        await using var factory = await PipelineTestHost.Create(owner, signals: signals).StartAsync(Cancel);
        var organization = await SeedOrganizationAsync(owner, Cancel);
        var project = await CreatedProjectAsync(factory.Services, organization, "Dry", Cancel);
        signals.Pulses.Clear();

        // The raw commit point.
        await using (var scope = Scope(factory, dryRun: true))
        {
            await using var connection = await OpenAsync(scope);
            await using var transaction = await connection.BeginTransactionAsync(Cancel);
            await EnqueueAndScheduleAsync(scope, connection, transaction, "raw");
            await scope.ServiceProvider.GetRequiredService<ChangeCommitter>().CommitAsync(transaction, Cancel);
        }

        // The tenant transaction.
        await using (var scope = Scope(factory, dryRun: true))
        {
            await using var tx = await scope.ServiceProvider.GetRequiredService<ITenantDatabase>().BeginAsync(project, DatabaseId.DefaultOf(project), TenantAccess.Bypass, null, Cancel);
            await tx.RunAsPlatformAsync((connection, transaction) => EnqueueAndScheduleAsync(scope, connection, transaction, "tenant"), Cancel);
            await tx.CommitAsync(Cancel);
        }

        // EF Core, with the two interceptors in the order UseOrvano adds them, and the other way round.
        foreach (var signalFirst in new[] { true, false })
        {
            await using var scope = Scope(factory, dryRun: true);
            await using var db = CoreContext(scope, signalFirst);
            await using var transaction = await db.Database.BeginTransactionAsync(Cancel);
            await EnqueueAndScheduleAsync(scope, (NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)transaction.GetDbTransaction(), "ef" + signalFirst);
            await transaction.CommitAsync(Cancel);
        }

        Assert.Equal(0L, await CountAsync(owner, "core.jobs"));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.schedules WHERE source = 'data'", Cancel));
        Assert.Empty(signals.Pulses);

        // The same three, for real, pulse Jobs and Schedules after the commit.
        await using (var scope = Scope(factory, dryRun: false))
        {
            await using var db = CoreContext(scope, signalFirst: false);
            await using var transaction = await db.Database.BeginTransactionAsync(Cancel);
            await EnqueueAndScheduleAsync(scope, (NpgsqlConnection)db.Database.GetDbConnection(), (NpgsqlTransaction)transaction.GetDbTransaction(), "real");
            Assert.Empty(signals.Pulses);
            await transaction.CommitAsync(Cancel);
        }

        Assert.Equal([PipelineSignal.Jobs, PipelineSignal.Schedules], signals.Pulses.Order());
        Assert.Equal(1L, await CountAsync(owner, "core.jobs"));
    }

    [Fact]
    public async Task Postgres_refuses_to_commit_a_dry_run_that_added_a_job_or_changed_a_schedule()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner).StartAsync(Cancel);

        foreach (var schedule in new[] { false, true })
        {
            await using var scope = Scope(factory, dryRun: true);
            await using var connection = await OpenAsync(scope);
            await using var transaction = await connection.BeginTransactionAsync(Cancel);
            if (schedule)
            {
                await scope.ServiceProvider.GetRequiredService<IScheduler>().UpsertAsync(connection, transaction, new ScheduleRequest<ProbeJob>("stray", "* * * * *", PipelineProbes.Work, new ProbeJob("x")), Cancel);
            }
            else
            {
                await scope.ServiceProvider.GetRequiredService<IJobQueue>().EnqueueAsync(connection, transaction, PipelineProbes.Work, new ProbeJob("x"), null, Cancel);
            }

            await AssertPostgresErrorAsync("OR002", () => transaction.CommitAsync(Cancel));
        }

        Assert.Equal(0L, await CountAsync(owner, "core.jobs"));
    }

    [Fact]
    public async Task A_change_whose_only_effect_is_a_job_or_a_schedule_marks_its_idempotency_key()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner).StartAsync(Cancel);

        foreach (var schedule in new[] { false, true })
        {
            var (id, token) = (Guid.CreateVersion7(), Guid.CreateVersion7());
            await ExecuteAsync(owner, """
                INSERT INTO core.idempotency_keys (id, scope, key, request_hash, state, claim_token, locked_until, created_at, expires_at)
                VALUES ($1, '\x01', $3, '\x02', 'started', $2, now() + interval '1 minute', now(), now() + interval '1 day')
                """, Cancel, id, token, "key-" + schedule);

            await using var scope = Scope(factory, dryRun: false);
            scope.ServiceProvider.GetRequiredService<IdempotencyClaim>().Set(id, token);
            await using var connection = await OpenAsync(scope);
            await using var transaction = await connection.BeginTransactionAsync(Cancel);
            if (schedule)
            {
                await scope.ServiceProvider.GetRequiredService<IScheduler>().UpsertAsync(connection, transaction, new ScheduleRequest<ProbeJob>("keyed", "* * * * *", PipelineProbes.Work, new ProbeJob("x")), Cancel);
            }
            else
            {
                await scope.ServiceProvider.GetRequiredService<IJobQueue>().EnqueueAsync(connection, transaction, PipelineProbes.Work, new ProbeJob("x"), null, Cancel);
            }

            await scope.ServiceProvider.GetRequiredService<ChangeCommitter>().CommitAsync(transaction, Cancel);
            Assert.Equal("committed", await ScalarAsync<string>(owner, "SELECT state FROM core.idempotency_keys WHERE id = $1", Cancel, id));
        }
    }

    [Fact]
    public async Task A_due_job_runs_a_later_one_waits_a_dedupe_key_holds_and_an_unknown_kind_stays_queued()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var clock = new ManualClock();
        await using var factory = await PipelineTestHost.Create(owner, clock: clock).StartAsync(Cancel);
        var probe = factory.Probe();
        var organization = await SeedOrganizationAsync(owner, Cancel);

        await factory.EnqueueAsync(PipelineProbes.Work, "later", Cancel, new EnqueueOptions { RunAt = clock.GetUtcNow().AddMinutes(5) });
        Assert.NotNull(await factory.EnqueueAsync(PipelineProbes.Work, "now", Cancel, new EnqueueOptions { DedupeKey = "only-one", OrganizationId = organization }));
        Assert.Null(await factory.EnqueueAsync(PipelineProbes.Work, "again", Cancel, new EnqueueOptions { DedupeKey = "only-one" }));
        await ExecuteAsync(owner, "INSERT INTO core.jobs (id, kind, payload, state, run_at, attempts, created_at) VALUES (gen_random_uuid(), 'nobody.knows', '{}', 'queued', now() - interval '1 day', 0, now())", Cancel);

        await factory.Jobs().RunJobsOnceAsync(Cancel);
        var run = Assert.Single(probe.Runs);
        Assert.Equal("now", run.Payload.Label);
        Assert.Equal(organization, run.OrganizationId);
        Assert.Equal(new TenantSnapshot(ActorType.System, organization.Value, null), Assert.Single(probe.Contexts));

        // Once the first is gone, the key is free again.
        Assert.NotNull(await factory.EnqueueAsync(PipelineProbes.Work, "again", Cancel, new EnqueueOptions { DedupeKey = "only-one" }));
        await factory.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(["now", "again"], probe.Runs.Select(r => r.Payload.Label));

        clock.Advance(TimeSpan.FromMinutes(5));
        await factory.Jobs().RunJobsOnceAsync(Cancel);
        Assert.Equal(["now", "again", "later"], probe.Runs.Select(r => r.Payload.Label));

        Assert.Equal(["nobody.knows:queued:0"], await ColumnAsync(owner, "SELECT kind || ':' || state || ':' || attempts FROM core.jobs", Cancel));
        await factory.Jobs().RefreshGaugesOnceAsync(Cancel);
        await factory.Jobs().RefreshGaugesOnceAsync(Cancel);
        Assert.Single(factory.Logs.Entries, e => e.Message.Contains("nobody.knows", StringComparison.Ordinal));
    }

    private static AsyncServiceScope Scope(OrvanoAppFactory factory, bool dryRun)
    {
        var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(ApiTestHost.NewAccount());
        if (dryRun)
        {
            scope.ServiceProvider.GetRequiredService<DryRunContext>().Activate();
        }

        return scope;
    }

    private static ValueTask<NpgsqlConnection> OpenAsync(AsyncServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);

    private static async Task EnqueueAndScheduleAsync(AsyncServiceScope scope, NpgsqlConnection connection, NpgsqlTransaction transaction, string name)
    {
        await scope.ServiceProvider.GetRequiredService<IJobQueue>().EnqueueAsync(connection, transaction, PipelineProbes.Work, new ProbeJob(name), null, Cancel);
        await scope.ServiceProvider.GetRequiredService<IScheduler>().UpsertAsync(connection, transaction, new ScheduleRequest<ProbeJob>(name, "* * * * *", PipelineProbes.Work, new ProbeJob(name)), Cancel);
    }

    private static CoreDbContext CoreContext(AsyncServiceScope scope, bool signalFirst)
    {
        var services = scope.ServiceProvider;
        var signal = new CommitSignalInterceptor(services.GetRequiredService<CommitSignals>(), services.GetRequiredService<IDryRunContext>());
        var dryRun = new DryRunCommitInterceptor(services.GetRequiredService<IDryRunContext>());
        var options = new DbContextOptionsBuilder<CoreDbContext>()
            .UseNpgsql(services.GetRequiredService<NpgsqlDataSource>())
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(signalFirst ? [signal, dryRun] : [dryRun, signal])
            .Options;
        return new CoreDbContext(options);
    }

    private static Task<long> CountAsync(string owner, string table) => ScalarAsync<long>(owner, $"SELECT count(*) FROM {table}", Cancel);
}
