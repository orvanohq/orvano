using Orvano.Modules.Functions;
using Orvano.Modules.Functions.Triggers;

namespace Orvano.UnitTests;

/// <summary>Spec 0064, AC-5 and AC-9: the cron line, zone and pattern rules, the retry wait and the cron call's body.</summary>
public sealed class TriggerRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 30, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("0 3 * * *", "Europe/Berlin", "2026-12-13T02:00:00+00:00")]
    [InlineData("*/15 * * * *", "UTC", "2026-12-12T10:45:00+00:00")]
    [InlineData("0 9 * * 1", "Asia/Tokyo", "2026-12-14T00:00:00+00:00")]
    public void A_valid_line_answers_its_next_run_in_its_zone(string cron, string zone, string next)
    {
        var (schedule, problem) = TriggerRules.Cron(cron, zone, Now);

        Assert.Null(problem);
        Assert.Equal(DateTimeOffset.Parse(next, System.Globalization.CultureInfo.InvariantCulture), schedule!.Next(Now));
    }

    [Theory]
    [InlineData("61 * * * *", "UTC", "function_trigger.cron_invalid")]
    [InlineData("* * * *", "UTC", "function_trigger.cron_invalid")]
    [InlineData("0 0 30 2 *", "UTC", "function_trigger.cron_invalid")]
    [InlineData("* * * * *", "Mars/Olympus", "function_trigger.time_zone_invalid")]
    [InlineData("61 * * * *", "Nowhere/Else", "function_trigger.time_zone_invalid")]
    public void A_bad_line_or_zone_answers_its_code(string cron, string zone, string code)
    {
        var (schedule, problem) = TriggerRules.Cron(cron, zone, Now);

        Assert.Null(schedule);
        Assert.Equal(code, problem!.Definition.Code);
    }

    [Fact]
    public void Patterns_follow_the_webhook_rules()
    {
        Assert.Equal(["user.*", "storage.file.created"], TriggerRules.Events(["user.*", "storage.file.created"]).Events);
        Assert.Equal("function_trigger.event_pattern_invalid", TriggerRules.Events(["nothing.here"]).Problem!.Definition.Code);
        Assert.Equal("function_trigger.event_pattern_invalid", TriggerRules.Events(["user.created", "user.created"]).Problem!.Definition.Code);
        Assert.Equal("function_trigger.event_pattern_invalid", TriggerRules.Events([.. Enumerable.Repeat("user.created", 21)]).Problem!.Definition.Code);
        Assert.Equal("function_trigger.event_pattern_invalid", TriggerRules.Events([]).Problem!.Definition.Code);
    }

    // covers: AC-16
    [Fact]
    public void Each_fire_job_runs_two_at_once_and_outlasts_the_longest_call_by_a_minute()
    {
        foreach (var options in new[] { FunctionsJobs.FireEvent.Options, FunctionsJobs.FireCron.Options })
        {
            Assert.Equal(2, options.MaxConcurrency);
            Assert.Equal(TimeSpan.FromMinutes(6), options.Timeout);
            Assert.True(options.MaxAttempts > 20, "room for Functions:Triggers:MaxAttempts at its largest");
        }

        Assert.Equal(TimeSpan.FromMilliseconds(RunOptions.ExecutorMaxTimeoutMs) + TimeSpan.FromMinutes(1), FunctionsJobs.FireEvent.Options.Timeout);
    }

    // covers: AC-15
    [Fact]
    public void A_busy_try_waits_5_then_20_then_80_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), TriggerCalls.RetryDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(20), TriggerCalls.RetryDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(80), TriggerCalls.RetryDelay(3));
    }

    [Fact]
    public void A_schedule_is_named_after_its_trigger()
    {
        var id = Orvano.Wire.Ids.TriggerId.New();

        Assert.Equal($"functions.trigger:{id.Value:D}", TriggerSchedules.Name(id));
        Assert.NotNull(FunctionsErrors.TriggerNotFound);
    }
}
