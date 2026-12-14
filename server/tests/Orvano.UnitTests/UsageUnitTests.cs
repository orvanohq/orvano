using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Orvano.Infrastructure.Api.Errors;
using Orvano.Modules.Usage;
using Orvano.Modules.Usage.Counting;
using Orvano.Modules.Usage.Persistence;
using Orvano.Modules.Usage.Reading;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>The Usage module's pure parts (spec 0084): the buffer, the health rule, the parameters and the settings.</summary>
public sealed class UsageUnitTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 10, 59, 59, 900, TimeSpan.Zero);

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

    private static UsageGauge Gauge(int webhooks = 0, int domains = 0) => new(3, 1, 2, 10, 1, webhooks, domains, Now);

    [Fact]
    public void A_count_keeps_the_hour_it_was_taken_in_and_a_put_back_count_returns() // covers: AC-3, AC-4
    {
        using var meters = new Meters();
        var buffer = new UsageBuffer(Options.Create(new UsageOptions()), new UsageMetrics(meters));
        var project = ProjectId.New();
        buffer.Request(project, 200, Now);
        buffer.Request(project, 503, Now);
        buffer.FunctionRun(project, failed: true, Now);
        buffer.Request(project, 200, Now.AddSeconds(1));

        var taken = buffer.Take(Now.AddSeconds(4));
        Assert.Equal(2, taken.Count);
        var ten = Assert.Single(taken, t => t.Key.Hour == new DateTimeOffset(2026, 12, 14, 10, 0, 0, TimeSpan.Zero));
        Assert.Equal(new UsageCounts(2, 1, 1, 1), ten.Value);
        Assert.Equal(new UsageCounts(1, 0, 0, 0), Assert.Single(taken, t => t.Key.Hour.Hour == 11).Value);

        // Taken counts leave; a failed write puts them back for the next take.
        Assert.Empty(buffer.Take(Now.AddSeconds(5)));
        buffer.PutBack(ten.Key, ten.Value);
        Assert.Equal(new UsageCounts(2, 1, 1, 1), Assert.Single(buffer.Take(Now.AddSeconds(6))).Value);
    }

    [Fact]
    public void Past_the_key_cap_a_new_key_is_dropped_and_old_hours_leave_the_table() // covers: AC-3
    {
        using var meters = new Meters();
        long dropped = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "orvano.usage.dropped")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => dropped += value);
        listener.Start();

        var buffer = new UsageBuffer(Options.Create(new UsageOptions { MaxPendingKeys = 1_000 }), new UsageMetrics(meters));
        var projects = Enumerable.Range(0, 1_001).Select(_ => ProjectId.New()).ToList();
        foreach (var project in projects)
        {
            buffer.Request(project, 200, Now);
        }

        Assert.Equal(1_000, buffer.KeyCount);
        Assert.Equal(1, dropped);

        // A key already held still counts.
        buffer.Request(projects[0], 200, Now);
        Assert.Equal(1, dropped);

        // Two hours later the 10:00 keys are emptied and removed.
        Assert.Equal(1_000, buffer.Take(Now.AddHours(2)).Count);
        Assert.Equal(0, buffer.KeyCount);
    }

    [Fact]
    public void Health_lists_failing_webhooks_domains_and_a_high_error_rate_in_order() // covers: AC-8
    {
        var options = new UsageHealthOptions();
        var fresh = HealthRule.Evaluate(null, 0, 0, options);
        Assert.Equal("healthy", fresh.Status);
        Assert.Empty(fresh.Issues);
        Assert.Empty(HealthRule.Evaluate(null, 99, 99, options).Issues);

        var busy = HealthRule.Evaluate(Gauge(webhooks: 2, domains: 1), 200, 12, options);
        Assert.Equal("attention", busy.Status);
        Assert.Equal([new HealthIssue("failing_webhooks", 2, null), new HealthIssue("failing_domains", 1, null), new HealthIssue("error_rate", 12, 200)], busy.Issues);

        Assert.Equal("healthy", HealthRule.Evaluate(Gauge(), 200, 9, options).Status);
        Assert.Equal("attention", HealthRule.Evaluate(Gauge(), 100, 5, options).Status);
        Assert.Equal("healthy", HealthRule.Evaluate(Gauge(), 100, 5, new UsageHealthOptions { ErrorRate = 0.06 }).Status);
    }

    [Fact]
    public void The_window_and_the_project_ids_are_parsed_or_refused_naming_the_parameter() // covers: AC-6, AC-7
    {
        static QueryCollection Query(string name, params string[] values) => new(new Dictionary<string, StringValues> { [name] = new StringValues(values) });

        Assert.Equal((UsageWindow.Day, 24), (UsageWindow.Parse(new QueryCollection()).Value, UsageWindow.Parse(new QueryCollection()).Hours));
        Assert.Equal(168, UsageWindow.Parse(Query("window", "7d")).Hours);
        foreach (var bad in new[] { Query("window", "30d"), Query("window", "24h", "7d") })
        {
            var refused = Assert.Throws<ApiException>(() => UsageWindow.Parse(bad));
            Assert.Equal("window", Assert.Single(refused.Errors!).Field);
        }

        var (a, b) = (ProjectId.New(), ProjectId.New());
        Assert.Equal([a, b], UsageProjectIds.Parse(Query("project_ids", $"{a},{b}")).Ids);
        var many = string.Join(",", Enumerable.Range(0, 101).Select(_ => ProjectId.New().ToString()));
        foreach (var bad in new[] { new QueryCollection(), Query("project_ids", ""), Query("project_ids", $"{a},{a}"), Query("project_ids", many), Query("project_ids", $"{a}, {b}"),
            Query("project_ids", "usr_01m9v8nd1pfybtbfgn77yzf14b") })
        {
            var refused = Assert.Throws<ApiException>(() => UsageProjectIds.Parse(bad));
            Assert.Equal("project_ids", Assert.Single(refused.Errors!).Field);
        }
    }

    [Fact]
    public void The_settings_are_checked_at_startup() // covers: AC-3, AC-4, AC-8, AC-9
    {
        var validator = new UsageOptionsValidator();
        Assert.True(validator.Validate(null, new UsageOptions()).Succeeded);
        var bad = validator.Validate(null, new UsageOptions
        {
            FlushInterval = TimeSpan.FromMinutes(6),
            MaxPendingKeys = 10,
            Retention = TimeSpan.FromDays(7),
            Health = new UsageHealthOptions { ErrorRate = 0, MinRequests = 0 },
        });
        Assert.Equal(["Usage:FlushInterval", "Usage:MaxPendingKeys", "Usage:Retention", "Usage:Health:ErrorRate", "Usage:Health:MinRequests"],
            bad.Failures!.Select(f => f.Split(' ')[2]));
    }
}
