using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Orvano.Contracts;
using static Orvano.IntegrationTests.EmailTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The <c>Email</c> settings are checked at startup, and the <c>Orvano.Email</c> meter records each send (spec 0017, AC-21).</summary>
public sealed class EmailStartupTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Email:Smtp:Timeout", "00:00:04")]
    [InlineData("Email:Smtp:Timeout", "00:00:56")]
    [InlineData("Email:Send:MaxAttempts", "0")]
    [InlineData("Email:Send:MaxAttempts", "21")]
    [InlineData("Email:Messages:Retention", "12:00:00")]
    [InlineData("Email:Messages:Retention", "366.00:00:00")]
    public async Task A_setting_out_of_range_stops_startup_and_names_the_setting(string setting, string value)
    {
        await using var host = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string> { [setting] = value });
        var failure = host.StartupValidationFailure();
        Assert.NotNull(failure);
        Assert.Contains(setting, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_smtp_timeout_not_below_the_idempotency_claim_lock_stops_startup()
    {
        await using var host = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string>
        {
            ["Email:Smtp:Timeout"] = "00:00:30",
            ["Api:Idempotency:ClaimLock"] = "00:00:30",
        });
        var failure = host.StartupValidationFailure();
        Assert.NotNull(failure);
        Assert.Contains("Api:Idempotency:ClaimLock", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_meter_counts_test_sends_and_auth_emails_by_kind_and_result_and_times_them()
    {
        var sends = new ConcurrentQueue<(string? Kind, string? Result)>();
        var durations = new ConcurrentQueue<string?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "Orvano.Email" && instrument.Name is "orvano.email.sends" or "orvano.email.send.duration")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => sends.Enqueue((Tag(tags, "kind"), Tag(tags, "result"))));
        listener.SetMeasurementEventCallback<double>((_, _, tags, _) => durations.Enqueue(Tag(tags, "result")));
        listener.Start();

        var (host, _, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await client.SaveSmtpAsync(admin, PlainSettings(mailpit.Mailpit), Cancel);
        (await client.TestSmtpAsync(admin, $"meter-{Guid.NewGuid():N}@example.com", Cancel)).EnsureSuccessStatusCode();
        await host.QueueAuthEmailAsync(LinkEmail(project, AuthEmailKind.Verification, $"meter-{Guid.NewGuid():N}@example.com", "https://app.example.com/v", DateTimeOffset.UtcNow.AddHours(1)), Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Contains(("smtp_test", "sent"), sends);
        Assert.Contains(("verification", "sent"), sends);
        Assert.Contains("sent", durations);
    }

    private static string? Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
    {
        foreach (var tag in tags)
        {
            if (tag.Key == name)
            {
                return tag.Value as string;
            }
        }

        return null;
    }
}
