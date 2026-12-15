using static Orvano.IntegrationTests.TelemetryTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Spec 0093, AC-12 and AC-13: no secret or raw request value reaches an exported log record.</summary>
public sealed class TelemetryLogLeakTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Exported_log_records_hold_none_of_the_sent_values_and_carry_the_request_ids() // covers: AC-6, AC-12, AC-13
    {
        await using var telemetry = await StartTelemetryAsync(postgres, Cancel);
        var script = await RunLeakScriptAsync(telemetry, Cancel);
        var logs = telemetry.Logs.All;
        Assert.NotEmpty(logs);

        foreach (var record in logs)
        {
            var text = record.ToString();
            Assert.True(!Leaks(text, script).Any(), $"A log record holds a sent value ({string.Join(", ", Leaks(text, script))}): {text}");
            Assert.Null(record.Exception);
        }

        // The probe's line inside the project request: redacted, with the request's IDs from its span.
        var probe = Assert.Single(logs, record => record.Category == ProbeCategory);
        Assert.StartsWith(ProbeLogMessage, probe.Message, StringComparison.Ordinal);
        Assert.Contains("[redacted]", probe.Message, StringComparison.Ordinal);
        Assert.Contains("[email]", probe.Message, StringComparison.Ordinal);
        Assert.Equal(script.LogRequestId, probe.Attribute("request_id"));
        Assert.Equal(script.Project, probe.Attribute("project_id"));

        // The thrown exceptions became a type and a stack trace, never a message.
        var failures = logs.Where(record => record.Attribute("exception.type") is not null).ToList();
        Assert.NotEmpty(failures);
        Assert.All(failures, record => Assert.Equal(typeof(InvalidOperationException).FullName, record.Attribute("exception.type")));
    }
}
