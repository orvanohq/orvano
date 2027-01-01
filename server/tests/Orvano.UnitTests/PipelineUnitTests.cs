using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Jobs;
using Orvano.Infrastructure.Pipeline;
using Orvano.Infrastructure.Scheduling;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The pure parts of spec 0008: topics, actors, the wake signals, retry waits and cron lines.</summary>
public sealed class PipelineUnitTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("storage.file.created", "posts", "storage.posts.created")]
    [InlineData("db.row.created", "shop.posts", "db.shop.posts.created")]
    [InlineData("db.row.created", "user-files_2", "db.user-files_2.created")]
    [InlineData("project.created", null, "project.created")]
    [InlineData("db.row.created", null, "db.row.created")]
    public void A_topic_puts_the_resource_in_the_middle_of_a_three_part_type(string type, string? resource, string topic) =>
        Assert.Equal(topic, EventTopic.Of(type, resource));

    [Theory]
    [InlineData("project.created", "posts")]
    [InlineData("db.row.created", "Posts")]
    [InlineData("db.row.created", "")]
    [InlineData("db.row.created", "a.b.c")]
    [InlineData("db.row.created", "a.")]
    [InlineData("db.row.created", ".b")]
    [InlineData("Not.A.Type", "posts")]
    public void A_topic_refuses_a_resource_on_a_two_part_type_and_a_bad_name(string type, string resource) =>
        Assert.Throws<ArgumentException>(() => EventTopic.Of(type, resource));

    [Fact]
    public void A_loops_waits_double_up_to_30_seconds_and_start_over_after_a_good_round()
    {
        var backoff = new LoopBackoff(TimeSpan.FromSeconds(1));
        Assert.Equal([1, 2, 4, 8, 16, 30, 30], Enumerable.Range(0, 7).Select(_ => (int)backoff.Next().TotalSeconds));
        backoff.Reset();
        Assert.Equal(TimeSpan.FromSeconds(1), backoff.Next());

        // A poll interval above the limit is never shortened.
        var slow = new LoopBackoff(TimeSpan.FromMinutes(1));
        Assert.Equal([60, 60], Enumerable.Range(0, 2).Select(_ => (int)slow.Next().TotalSeconds));
    }

    [Fact]
    public void A_resource_name_is_1_to_63_lowercase_letters_digits_underscores_or_hyphens()
    {
        Assert.True(EventTopic.IsValidResource(new string('a', 63)));
        Assert.False(EventTopic.IsValidResource(new string('a', 64)));
        Assert.False(EventTopic.IsValidResource(null));
    }

    [Fact]
    public void An_actor_gets_the_prefix_that_fits_its_type_and_the_system_has_no_id()
    {
        var id = Guid.CreateVersion7();
        Assert.Equal(AccountId.From(id).ToString(), EventActor.From(ActorType.Account, id).Id);
        Assert.Equal(UserId.From(id).ToString(), EventActor.From(ActorType.User, id).Id);
        Assert.Equal(ApiKeyId.From(id).ToString(), EventActor.From(ActorType.ApiKey, id).Id);
        Assert.Equal(AgentTokenId.From(id).ToString(), EventActor.From(ActorType.Agent, id).Id);
        Assert.StartsWith("agt_", EventActor.From(ActorType.Agent, id).Id, StringComparison.Ordinal);
        Assert.Null(EventActor.From(ActorType.System, null).Id);
        Assert.Null(EventActor.From(ActorType.System, id).Id);
        Assert.Throws<ArgumentException>(() => EventActor.From(ActorType.User, null));
    }

    [Fact]
    public void The_catalog_refuses_a_resource_noun_on_a_two_part_type_or_a_bad_noun()
    {
        var info = Orvano.Wire.OrvanoJsonContext.Default.ProjectCreated;
        Assert.Contains("three parts", Assert.Throws<InvalidOperationException>(() =>
            new EventCatalog([new EventRegistration([new EventDefinition<ProjectCreated>("note.added", "s", "d", info, resource: "table")])])).Message, StringComparison.Ordinal);
        Assert.Contains("grammar", Assert.Throws<InvalidOperationException>(() =>
            new EventCatalog([new EventRegistration([new EventDefinition<ProjectCreated>("db.row.added", "s", "d", info, resource: "Table")])])).Message, StringComparison.Ordinal);
        Assert.Equal("table", Assert.Single(new EventCatalog([new EventRegistration([new EventDefinition<ProjectCreated>("db.row.added", "s", "d", info, resource: "table")])]).All).Resource);
    }

    [Fact]
    public async Task One_pulse_wakes_every_waiter_and_a_pulse_before_the_wait_is_not_lost()
    {
        var signals = new PipelineSignals();
        var seen = signals.Generation(PipelineSignal.Events);
        var waiters = Enumerable.Range(0, 3).Select(_ => signals.WaitAsync(PipelineSignal.Events, seen, TimeSpan.FromMinutes(1), Cancel)).ToList();
        Assert.All(waiters, w => Assert.False(w.IsCompleted));

        signals.Pulse(PipelineSignal.Events);
        var woken = await Task.WhenAll(waiters).WaitAsync(TimeSpan.FromSeconds(5), Cancel);
        Assert.All(woken, generation => Assert.Equal(seen + 1, generation));

        // A pulse while the waiter was busy: the next wait returns at once.
        signals.Pulse(PipelineSignal.Jobs);
        Assert.Equal(1, await signals.WaitAsync(PipelineSignal.Jobs, 0, TimeSpan.FromMinutes(1), Cancel).WaitAsync(TimeSpan.FromSeconds(1), Cancel));

        // No pulse: the timeout returns the same generation.
        Assert.Equal(0, await signals.WaitAsync(PipelineSignal.Schedules, 0, TimeSpan.FromMilliseconds(50), Cancel));
    }

    [Fact]
    public void Commit_signals_pulse_only_what_was_marked_and_only_on_flush()
    {
        var signals = new PipelineSignals();
        var commit = new CommitSignals(signals);
        commit.Mark(PipelineSignal.Outbox);
        commit.Mark(PipelineSignal.Jobs);
        commit.Clear();
        commit.Flush();
        Assert.Equal(0, signals.Generation(PipelineSignal.Outbox));

        commit.Mark(PipelineSignal.Outbox);
        commit.Flush();
        commit.Flush();
        Assert.Equal(1, signals.Generation(PipelineSignal.Outbox));
        Assert.Equal(0, signals.Generation(PipelineSignal.Jobs));
    }

    [Fact]
    public void The_default_job_waits_are_5_20_80_320_then_900_seconds()
    {
        var options = new JobOptions();
        Assert.Equal([5d, 20, 80, 320, 900, 900, 900], Enumerable.Range(1, 7).Select(n => options.RetryDelay(n).TotalSeconds));
        Assert.Equal(8, options.MaxAttempts);
        Assert.InRange(Enumerable.Range(1, 7).Sum(n => options.RetryDelay(n).TotalMinutes), 52, 53);
    }

    [Fact]
    public void A_consumer_waits_1_5_25_and_125_seconds_between_tries_of_one_event() =>
        Assert.Equal([1d, 5, 25, 125], Enumerable.Range(1, 4).Select(n => EventConsumerService.RetryWait(n).TotalSeconds));

    [Fact]
    public void A_cron_line_runs_strictly_after_the_given_time_in_utc()
    {
        var schedule = CronSchedule.Parse("*/10 * * * *", "UTC");
        var at = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(at.AddMinutes(10), schedule.Next(at));
        Assert.Equal(at.AddMinutes(10), schedule.Next(at.AddSeconds(30)));
    }

    [Fact]
    public void Nine_in_the_morning_in_amsterdam_moves_in_utc_across_the_spring_shift()
    {
        var schedule = CronSchedule.Parse("0 9 * * *", "Europe/Amsterdam");

        // 2026-03-29 01:00 UTC the clocks go from CET (UTC+1) to CEST (UTC+2).
        var before = schedule.Next(new DateTimeOffset(2026, 3, 28, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTimeOffset(2026, 3, 28, 8, 0, 0, TimeSpan.Zero), before);
        Assert.Equal(new DateTimeOffset(2026, 3, 29, 7, 0, 0, TimeSpan.Zero), schedule.Next(before!.Value));
        Assert.Equal(TimeSpan.Zero, schedule.Next(before.Value)!.Value.Offset);
    }

    [Theory]
    [InlineData("* * * *", "UTC", "5 fields")]
    [InlineData("* * * * * *", "UTC", "5 fields")]
    [InlineData("61 * * * *", "UTC", "cannot be read")]
    [InlineData("* * * * *", "Mars/Olympus", "unknown")]
    [InlineData("* * * * *", "", "empty")]
    public void A_bad_cron_line_or_zone_is_refused_with_a_reason(string cron, string zone, string reason)
    {
        Assert.False(CronSchedule.TryParse(cron, zone, out _, out var error));
        Assert.Contains(reason, error, StringComparison.Ordinal);
        Assert.Contains(reason, Assert.Throws<ArgumentException>(() => CronSchedule.Parse(cron, zone)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Job_options_out_of_range_and_a_bad_or_repeated_kind_stop_the_registry()
    {
        var info = Orvano.Wire.OrvanoJsonContext.Default.ProjectCreated;
        static JobRegistration Of(JobDefinition<ProjectCreated> definition) => new(definition, (_, _, _) => Task.CompletedTask);

        Assert.Throws<InvalidOperationException>(() => new JobRegistry([Of(new("Bad Kind", info))]));
        Assert.Throws<InvalidOperationException>(() => new JobRegistry([Of(new("a.b", info)), Of(new("a.b", info))]));
        Assert.Throws<InvalidOperationException>(() => new JobRegistry([Of(new("a.b", info, new JobOptions { MaxAttempts = 0 }))]));
        Assert.Throws<InvalidOperationException>(() => new JobRegistry([Of(new("a.b", info, new JobOptions { BackoffFactor = 11 }))]));
        Assert.Throws<InvalidOperationException>(() => new JobRegistry([Of(new("a.b", info, new JobOptions { Timeout = TimeSpan.Zero }))]));
        Assert.Throws<InvalidOperationException>(() => new JobRegistry([Of(new("a.b", info, new JobOptions { MaxConcurrency = 0 }))]));
        Assert.Equal(["a.b", "c.d"], new JobRegistry([Of(new("c.d", info)), Of(new("a.b", info))]).Kinds);
    }
}
