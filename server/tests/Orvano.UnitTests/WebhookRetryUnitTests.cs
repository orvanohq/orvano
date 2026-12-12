using System.Text.Json;
using Orvano.Modules.Webhooks.Delivery;
using Orvano.Modules.Webhooks.Messages;
using Orvano.Wire.Ids;

namespace Orvano.UnitTests;

/// <summary>Spec 0058: the retry table, the health rule, the log's redaction and the test body (AC-1, AC-6, AC-12, AC-13).</summary>
public sealed class WebhookRetryUnitTests
{
    private static readonly DateTimeOffset Made = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private const string Secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";

    [Fact]
    public void The_retry_table_waits_10s_1m_5m_30m_2h_6h_15h_then_stops_after_try_8()
    {
        var now = Made;
        var waits = new List<TimeSpan>();
        for (var number = 1; number < RetrySchedule.AutomaticTries; number++)
        {
            var next = RetrySchedule.NextAttempt(number, Made, now, 1.0)!.Value;
            waits.Add(next - now);
            now = next;
        }

        Assert.Equal([TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(6), TimeSpan.FromHours(15)],
            waits);
        Assert.Null(RetrySchedule.NextAttempt(8, Made, Made, 1.0));
        Assert.Null(RetrySchedule.NextAttempt(0, Made, Made, 1.0));
    }

    [Fact]
    public void The_schedule_of_one_message_fits_in_24_hours_and_jitter_stays_within_ten_percent()
    {
        // Every wait at the top of the jitter still ends before created_at + 24 h, so all 8 tries happen.
        var now = Made;
        for (var number = 1; number < RetrySchedule.AutomaticTries; number++)
        {
            now = RetrySchedule.NextAttempt(number, Made, now, 1.1)!.Value;
        }

        Assert.True(now <= Made + RetrySchedule.Window);
        Assert.Equal(Made.AddSeconds(9), RetrySchedule.NextAttempt(1, Made, Made, 0.5));
        Assert.Equal(Made.AddSeconds(11), RetrySchedule.NextAttempt(1, Made, Made, 3.0));

        // A try that is late (the lane was busy) is clamped to the window's end.
        Assert.Equal(Made + RetrySchedule.Window, RetrySchedule.NextAttempt(7, Made, Made.AddHours(20), 1.0));
    }

    [Fact]
    public void The_jitter_source_answers_within_its_bounds()
    {
        var jitter = new WebhookJitter();
        for (var i = 0; i < 1_000; i++)
        {
            var value = jitter.Next();
            Assert.InRange(value, RetrySchedule.MinJitter, RetrySchedule.MaxJitter);
        }
    }

    [Theory]
    [InlineData(DeliveryOutcome.ConnectFailed, true)]
    [InlineData(DeliveryOutcome.DnsFailed, true)]
    [InlineData(DeliveryOutcome.Timeout, true)]
    [InlineData(DeliveryOutcome.TlsFailed, true)]
    [InlineData(DeliveryOutcome.HttpStatus, true)]
    [InlineData(DeliveryOutcome.Redirect, false)]
    [InlineData(DeliveryOutcome.AddressNotAllowed, false)]
    [InlineData(DeliveryOutcome.SecretUnavailable, false)]
    public void Only_the_receivers_failures_are_retried(string error, bool retried) =>
        Assert.Equal(retried, DeliveryOutcome.Fail(error).Retryable);

    [Fact]
    public void Health_counts_only_real_tries_after_the_reset_and_not_a_missing_secret()
    {
        var reset = Made;
        var failure = DeliveryOutcome.Fail(DeliveryOutcome.HttpStatus, 500);
        Assert.True(EndpointHealth.Counts(false, Made, reset, failure));
        Assert.False(EndpointHealth.Counts(true, Made, reset, failure));
        Assert.False(EndpointHealth.Counts(false, Made.AddSeconds(-1), reset, failure));
        Assert.False(EndpointHealth.Counts(false, Made, reset, DeliveryOutcome.Fail(DeliveryOutcome.SecretUnavailable)));

        Assert.Equal(Made, EndpointHealth.After(null, Made, failure));
        Assert.Equal(Made.AddDays(-1), EndpointHealth.After(Made.AddDays(-1), Made, failure));
        Assert.Null(EndpointHealth.After(Made.AddDays(-1), Made, DeliveryOutcome.Ok(200, TimeSpan.FromMilliseconds(5))));
    }

    [Fact]
    public void An_endpoint_turns_off_only_when_on_and_failing_for_the_whole_period()
    {
        var after = TimeSpan.FromDays(5);
        Assert.True(EndpointHealth.TurnsOff(true, Made, Made.AddDays(5), after));
        Assert.False(EndpointHealth.TurnsOff(true, Made, Made.AddDays(5).AddSeconds(-1), after));
        Assert.False(EndpointHealth.TurnsOff(false, Made, Made.AddDays(9), after));
        Assert.False(EndpointHealth.TurnsOff(true, null, Made.AddDays(9), after));
    }

    [Fact]
    public void The_sent_signature_header_shows_every_signature_redacted()
    {
        var header = "v1,K5oZfzN95Z9UVu1EsfQmfVNQhnkZ2pj9o9NDN/H/pI4= v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=";
        Assert.Equal("v1,[redacted] v1,[redacted]", LogRedaction.Signature(header));
    }

    [Fact]
    public void An_echoed_signature_and_the_secrets_are_scrubbed_from_the_answer()
    {
        var echoed = "got v1,K5oZfzN95Z9UVu1EsfQmfVNQhnkZ2pj9o9NDN/H/pI4= with " + Secret + " and " + Secret["whsec_".Length..];
        var scrubbed = LogRedaction.Scrub(echoed, [Secret, Secret["whsec_".Length..]]);
        Assert.Equal("got [redacted] with [redacted] and [redacted]", scrubbed);
        Assert.DoesNotContain("whsec_", scrubbed, StringComparison.Ordinal);
    }

    [Fact]
    public void Response_headers_keep_their_order_lower_case_names_and_hide_credentials()
    {
        var kept = LogRedaction.Headers(
            [("Content-Type", "text/plain"), ("Set-Cookie", "session=abc"), ("WWW-Authenticate", "Basic"), ("X-Echo", Secret), ("Authorization", "Bearer x")], [Secret]);
        Assert.Equal(["content-type: text/plain", "set-cookie: [redacted]", "www-authenticate: [redacted]", "x-echo: [redacted]", "authorization: [redacted]"],
            kept.Select(h => $"{h.Name}: {h.Value}"));
    }

    [Fact]
    public void Response_headers_stop_at_50_or_8_KiB()
    {
        var many = Enumerable.Range(0, 80).Select(i => ($"X-H{i}", "v"));
        Assert.Equal(LogRedaction.MaxHeaders, LogRedaction.Headers(many, []).Count);

        var large = Enumerable.Range(0, 10).Select(i => ($"X-Big{i}", new string('a', 1_000)));
        var kept = LogRedaction.Headers(large, []);
        Assert.Equal(8, kept.Count);
        Assert.True(kept.Sum(h => h.Name.Length + h.Value.Length) <= LogRedaction.MaxHeaderBytes);
    }

    [Fact]
    public void A_body_keeps_4096_bytes_and_turns_nul_and_bad_bytes_into_replacement_characters()
    {
        var bytes = new byte[10_240];
        Array.Fill(bytes, (byte)'a');
        Assert.Equal(LogRedaction.MaxBodyBytes, LogRedaction.Body(bytes, []).Length);

        var odd = LogRedaction.Body([(byte)'o', 0, (byte)'k', 0xC3, 0x28], []);
        Assert.Equal("o�k�(", odd);
        Assert.DoesNotContain('\0', odd);
    }

    [Fact]
    public void A_test_body_has_the_delivery_shape_with_the_webhook_id()
    {
        var eventId = EventId.New();
        var webhookId = WebhookId.New();
        var body = JsonDocument.Parse(TestMessages.Body(eventId, webhookId, Made)).RootElement;
        Assert.Equal(["id", "type", "topic", "occurred_at", "data"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(eventId.ToString(), body.GetProperty("id").GetString());
        Assert.Equal("webhook.test", body.GetProperty("type").GetString());
        Assert.Equal("webhook.test", body.GetProperty("topic").GetString());
        Assert.Equal(webhookId.ToString(), body.GetProperty("data").GetProperty("webhook_id").GetString());
        Assert.Equal(Made, body.GetProperty("occurred_at").GetDateTimeOffset());
    }
}
