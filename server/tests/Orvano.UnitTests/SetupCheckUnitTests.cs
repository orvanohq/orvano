using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orvano.Contracts;
using Orvano.Infrastructure.Setup;
using Orvano.Modules.Email.Smtp;
using Orvano.Modules.Functions.Setup;
using Orvano.Modules.GitHub.Reachability;
using Orvano.Modules.Projects.Members;
using Orvano.Wire.Sandbox;

namespace Orvano.UnitTests;

/// <summary>Spec 0091: the run, its cache and coverage (AC-2, AC-3) and the module checks' verdicts (AC-12 to AC-16).</summary>
public sealed class SetupCheckUnitTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public void The_coverage_check_names_a_missing_or_doubled_id()
    {
        SetupChecks.CheckCoverage([new SetupCheckSource(typeof(Answering), SetupCheckIds.All)]);
        var missing = Assert.Throws<InvalidOperationException>(() => SetupChecks.CheckCoverage([new SetupCheckSource(typeof(Answering), SetupCheckIds.All.Skip(1).ToList())]));
        Assert.Contains("domain", missing.Message, StringComparison.Ordinal);
        var doubled = Assert.Throws<InvalidOperationException>(() => SetupChecks.CheckCoverage(
            [new SetupCheckSource(typeof(Answering), SetupCheckIds.All), new SetupCheckSource(typeof(Hanging), [SetupCheckIds.Smtp])]));
        Assert.Contains("'smtp'", doubled.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_source_that_throws_hangs_or_answers_wrong_ids_gives_check_failed_in_time_and_the_answer_keeps_the_order()
    {
        var (checks, logs) = Build(new()
        {
            [typeof(FirstFour)] = [SetupCheckIds.Domain, SetupCheckIds.Https, SetupCheckIds.FunctionRunner, SetupCheckIds.Database],
            [typeof(Throwing)] = [SetupCheckIds.Admin],
            [typeof(Hanging)] = [SetupCheckIds.Smtp],
            [typeof(WrongIds)] = [SetupCheckIds.SitesDns, SetupCheckIds.GitHub],
        });
        var started = TimeProvider.System.GetTimestamp();
        var run = await checks.GetAsync(TimeSpan.Zero, Cancel);
        Assert.True(TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(7));

        Assert.Equal(SetupCheckIds.All, run.Checks.Select(c => c.Id));
        Assert.Equal(["passed", "passed", "passed", "passed", "check_failed", "check_failed", "check_failed", "check_failed"],
            run.Checks.Select(c => c.Status == SetupCheckStatus.Passed ? "passed" : c.Reason));
        Assert.All(run.Checks.Where(c => c.Reason == SetupCheckIds.CheckFailed), c => Assert.Equal(SetupCheckIds.CheckFailedDetail, c.Detail));
        Assert.False(run.Checks.Single(c => c.Id == SetupCheckIds.GitHub).Required);
        Assert.True(run.HasCheckFailed);

        // The log names the IDs and the exception type, never its message.
        Assert.Contains(logs.Lines, line => line.Contains("admin", StringComparison.Ordinal) && line.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, line => line.Contains(Throwing.Secret, StringComparison.Ordinal));

        var report = SetupCheckReport.From(run);
        Assert.Equal((7, 4), (report.Required, report.Passed));
    }

    [Fact]
    public async Task A_source_that_ignores_its_token_keeps_its_services_until_it_ends()
    {
        Lingering.Reset();
        var (checks, _) = Build(new()
        {
            [typeof(FirstFour)] = [SetupCheckIds.Domain, SetupCheckIds.Https, SetupCheckIds.FunctionRunner, SetupCheckIds.Database],
            [typeof(Lingering)] = [SetupCheckIds.Admin, SetupCheckIds.Smtp, SetupCheckIds.SitesDns, SetupCheckIds.GitHub],
        });

        var run = await checks.GetAsync(TimeSpan.Zero, Cancel);

        Assert.Equal(SetupCheckIds.CheckFailed, run.Checks.Single(c => c.Id == SetupCheckIds.Admin).Reason);
        Lingering.Release();
        Assert.False(await Lingering.DisposedWhenUsed.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel));
        await Lingering.Witness!.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(10), Cancel);
    }

    [Fact]
    public async Task A_run_is_reused_within_max_age_joined_while_running_and_never_restarted_inside_the_minimum_interval()
    {
        Counting.Reset();
        var clock = new MovableClock();
        var (checks, _) = Build(new() { [typeof(Counting)] = SetupCheckIds.All }, clock);

        var first = await Task.WhenAll(checks.GetAsync(TimeSpan.Zero, Cancel), checks.GetAsync(TimeSpan.Zero, Cancel));
        Assert.Equal(1, Counting.Runs);
        Assert.Same(first[0], first[1]);

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Same(first[0], await checks.GetAsync(TimeSpan.Zero, Cancel));
        Assert.Equal(1, Counting.Runs);

        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Same(first[0], await checks.GetAsync(TimeSpan.FromSeconds(300), Cancel));
        var fresh = await checks.GetAsync(TimeSpan.FromSeconds(5), Cancel);
        Assert.NotSame(first[0], fresh);
        Assert.Equal(2, Counting.Runs);
    }

    [Fact]
    public async Task A_run_with_a_check_failed_is_reused_for_fifteen_seconds_at_most()
    {
        var clock = new MovableClock();
        var (checks, _) = Build(new() { [typeof(Answering)] = SetupCheckIds.All.Take(7).ToList(), [typeof(Throwing)] = [SetupCheckIds.GitHub] }, clock);
        var first = await checks.GetAsync(TimeSpan.Zero, Cancel);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Same(first, await checks.GetAsync(TimeSpan.FromSeconds(3600), Cancel));
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.NotSame(first, await checks.GetAsync(TimeSpan.FromSeconds(3600), Cancel));
    }

    [Theory]
    [InlineData(true, true, true, "ready")]
    [InlineData(false, false, false, "docker_unreachable")]
    [InlineData(true, false, false, "docker_unsupported")]
    [InlineData(true, true, false, "runtime_missing")]
    public void The_runner_check_reads_docker_before_the_runtime(bool reachable, bool supported, bool runtime, string reason)
    {
        var result = RunnerSetupCheck.Judge(new SandboxStatus(new SandboxDockerStatus(reachable, supported, "27.3.1", "1.47"), new SandboxRuntimeStatus("runsc", runtime), 0, 0, 0, 0));
        Assert.Equal(reason, result.Reason);
        Assert.True(result.Required);
        if (reason == "ready")
        {
            Assert.Equal("orvano-executor reached Docker 27.3.1 through the socket proxy, runtime runsc.", result.Detail);
        }
    }

    [Fact]
    public void The_database_check_passes_17_with_the_backup_note_and_flags_older()
    {
        var current = DatabaseSetupCheck.Judge("17.2 (Debian 17.2-1.pgdg120+1)", 170002);
        Assert.Equal((SetupCheckStatus.Passed, "connected_no_backups"), (current.Status, current.Reason));
        Assert.StartsWith("PostgreSQL 17.2 answered. Automatic backups come in a later version", current.Detail, StringComparison.Ordinal);
        Assert.Equal("old_version", DatabaseSetupCheck.Judge("16.4", 160004).Reason);
    }

    [Theory]
    [InlineData(1, "ada@example.com is the instance admin.")]
    [InlineData(2, "ada@example.com and 1 other are admins.")]
    [InlineData(5, "ada@example.com and 4 others are admins.")]
    public void The_admin_detail_names_the_first_admin_and_counts_the_rest(int total, string detail) =>
        Assert.Equal(detail, AdminSetupCheck.Detail("ada@example.com", total));

    [Fact]
    public void The_smtp_check_sorts_a_failure_by_its_step_and_shows_the_server_text()
    {
        var settings = new SmtpSettings("smtp.example.com", 587, SmtpSecurity.StartTls, "mailer", null, "noreply@example.com", null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
        var signedIn = SmtpSetupCheck.Judge(settings, null);
        Assert.Equal(("signed_in", "Orvano signed in to smtp.example.com:587 (STARTTLS)."), (signedIn.Reason, signedIn.Detail));
        Assert.Equal("Orvano connected to smtp.example.com:587 (STARTTLS).", SmtpSetupCheck.Judge(settings with { Username = null }, null).Detail);
        Assert.Equal("connect_failed", SmtpSetupCheck.Judge(settings, new SmtpFailure("Could not connect", false, SmtpStep.Connect, null)).Reason);
        Assert.Equal("tls_failed", SmtpSetupCheck.Judge(settings, new SmtpFailure("TLS failed", false, SmtpStep.Connect, null, Tls: true)).Reason);
        var auth = SmtpSetupCheck.Judge(settings, new SmtpFailure("535 bad credentials", false, SmtpStep.Authenticate, 535));
        Assert.Equal(("auth_failed", "535 bad credentials"), (auth.Reason, auth.Detail));
    }

    [Theory]
    [InlineData(PublicUrlVerdict.Likely, SetupCheckStatus.Passed, "connected", "The GitHub App orvano-acme is connected.")]
    [InlineData(PublicUrlVerdict.Unknown, SetupCheckStatus.Passed, "connected", "The GitHub App orvano-acme is connected. Why.")]
    [InlineData(PublicUrlVerdict.Unlikely, SetupCheckStatus.Attention, "webhooks_unlikely", "The GitHub App orvano-acme is connected, but Why.")]
    [InlineData(PublicUrlVerdict.Unreachable, SetupCheckStatus.Attention, "webhooks_unreachable", "The GitHub App orvano-acme is connected, but Why.")]
    public void The_github_check_is_never_required_and_follows_the_public_url_verdict(string verdict, SetupCheckStatus status, string reason, string detail)
    {
        var result = GitHubSetupCheck.Judge("orvano-acme", new PublicUrlVerdict(verdict, "Why."));
        Assert.Equal((status, reason, detail, false), (result.Status, result.Reason, result.Detail, result.Required));
    }

    private static (SetupChecks Checks, ListLogger Logs) Build(Dictionary<Type, IReadOnlyList<string>> sources, TimeProvider? clock = null)
    {
        var services = new ServiceCollection();
        services.AddScoped<ScopedWitness>();
        foreach (var type in sources.Keys)
        {
            services.AddScoped(type);
        }

        var provider = services.BuildServiceProvider();
        var logs = new ListLogger();
        var checks = new SetupChecks(sources.Select(pair => new SetupCheckSource(pair.Key, pair.Value)), provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new SetupCheckOptions { TimeoutSeconds = 5, MinIntervalSeconds = 5 }), clock ?? TimeProvider.System, logs);
        return (checks, logs);
    }

    private static IReadOnlyList<SetupCheckResult> Pass(IEnumerable<string> ids) =>
        [.. ids.Select(id => id == SetupCheckIds.GitHub ? SetupCheckResult.Optional(id, "not_connected", "None.") : SetupCheckResult.Passed(id, "ok", "Fine."))];

    private sealed class Answering : ISetupCheck
    {
        public static IReadOnlyList<string> Ids => [];

        public Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken cancellationToken) => Task.FromResult(Pass(SetupCheckIds.All.Take(7)));
    }

    private sealed class FirstFour : ISetupCheck
    {
        public static IReadOnlyList<string> Ids => [];

        public Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken cancellationToken) => Task.FromResult(Pass(SetupCheckIds.All.Take(4)));
    }

    private sealed class Counting : ISetupCheck
    {
        private static int _runs;

        public static int Runs => Volatile.Read(ref _runs);

        public static IReadOnlyList<string> Ids => SetupCheckIds.All;

        public static void Reset() => Volatile.Write(ref _runs, 0);

        public async Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runs);
            await Task.Delay(100, cancellationToken);
            return Pass(SetupCheckIds.All);
        }
    }

    private sealed class Throwing : ISetupCheck
    {
        public const string Secret = "smtp-password-hunter2";

        public static IReadOnlyList<string> Ids => [];

        public Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken cancellationToken) => throw new InvalidOperationException(Secret);
    }

    private sealed class Hanging : ISetupCheck
    {
        public static IReadOnlyList<string> Ids => [];

        public async Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken cancellationToken)
        {
            // Ignores its token on purpose: the answer must not wait for it.
            await Task.Delay(TimeSpan.FromMinutes(5), CancellationToken.None);
            return [];
        }
    }

    private sealed class ScopedWitness : IDisposable
    {
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Dispose() => Disposed.TrySetResult();
    }

    private sealed class Lingering(ScopedWitness witness) : ISetupCheck
    {
        private static TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static IReadOnlyList<string> Ids => [];

        public static ScopedWitness? Witness { get; private set; }

        public static TaskCompletionSource<bool> DisposedWhenUsed { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static void Reset()
        {
            _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            DisposedWhenUsed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Witness = null;
        }

        public static void Release() => _gate.TrySetResult();

        public async Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken cancellationToken)
        {
            Witness = witness;

            // Ignores its token on purpose, then uses its scoped service after the answer has gone.
            await _gate.Task;
            DisposedWhenUsed.TrySetResult(witness.Disposed.Task.IsCompleted);
            return [];
        }
    }

    private sealed class WrongIds : ISetupCheck
    {
        public static IReadOnlyList<string> Ids => [];

        public Task<IReadOnlyList<SetupCheckResult>> RunAsync(CancellationToken cancellationToken) => Task.FromResult(Pass([SetupCheckIds.SitesDns, SetupCheckIds.Smtp]));
    }

    private sealed class MovableClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<SetupChecks>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Lines)
            {
                Lines.Add(formatter(state, exception) + (exception?.Message ?? ""));
            }
        }
    }
}
