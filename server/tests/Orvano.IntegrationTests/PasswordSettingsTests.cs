using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The settings of spec 0018 are checked at startup and its metrics are recorded (AC-19).</summary>
public sealed class PasswordSettingsTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private const string NewPassword = "quiet harbor compass 17";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Auth:BreachedPasswords:RangeUrl", "not a url")]
    [InlineData("Auth:BreachedPasswords:RangeUrl", "ftp://mirror.internal/range/")]
    [InlineData("Auth:BreachedPasswords:RangeUrl", "https://mirror.internal/range")]
    [InlineData("Auth:BreachedPasswords:RangeUrl", "https://mirror.internal/range/?key=1")]
    [InlineData("Auth:BreachedPasswords:RangeUrl", "https://user:secret@mirror.internal/range/")]
    [InlineData("Auth:BreachedPasswords:Timeout", "00:00:00.4")]
    [InlineData("Auth:BreachedPasswords:Timeout", "00:00:11")]
    [InlineData("Auth:UserEmails:VerificationLifetime", "00:59:00")]
    [InlineData("Auth:UserEmails:VerificationLifetime", "6.00:01:00")]
    [InlineData("Auth:UserEmails:PasswordResetLifetime", "00:04:00")]
    [InlineData("Auth:UserEmails:PasswordResetLifetime", "1.00:01:00")]
    public async Task A_setting_out_of_range_stops_startup_and_names_the_setting(string setting, string value)
    {
        await using var host = new OrvanoAppFactory(await postgres.CreateDatabaseAsync(), settings: new Dictionary<string, string> { [setting] = value });

        var failure = host.StartupValidationFailure();

        Assert.NotNull(failure);
        Assert.Contains(setting, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_flow_records_its_metric()
    {
        var measured = new ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "Orvano.Auth")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measured.Add(instrument.Name + string.Concat(tags.ToArray().Select(t => $" {t.Key}={t.Value}"))));
        listener.Start();

        // The check off: a test host leaves it off.
        var (off, _, offAdmin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using (off)
        {
            using var offClient = off.Client();
            var (offProject, _) = await offClient.ProjectWithKeyAsync(offAdmin, Cancel);
            await offClient.SignUpAsync(offProject, NewEmail(), Cancel);
        }

        var range = new FakeRangeHandler();
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, BreachTestSupport.On(), services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            BreachTestSupport.UseFakeRange(services, range);
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();

        // Breach check: breached, unavailable, clean; sign ups with and without a link.
        range.Answer = (_, _) => Task.FromResult(FakeRangeHandler.Listing(UserPassword));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email, password = UserPassword }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        range.Answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await client.SignUpAsync(project, NewEmail(), Cancel);
        range.Answer = (_, _) => Task.FromResult(FakeRangeHandler.Range());
        await JsonAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email, password = UserPassword, redirect_url = AppUrl }), Cancel),
            HttpStatusCode.Created, Cancel);

        // Sign ins: invalid five times, then throttled.
        for (var i = 0; i < 5; i++)
        {
            using var _ = await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = $"wrong password {i}" }), Cancel);
        }

        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = UserPassword }), Cancel),
            HttpStatusCode.TooManyRequests, "auth.sign_in_throttled");

        // Links: a verify used, a bad token refused, a reset used; then a change and a good sign in.
        var verify = await host.LinkToAsync(mailpit.Mailpit, email, Cancel);
        await JsonAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/email/verify", project, new { token = TokenOf(verify) }), Cancel), HttpStatusCode.OK, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/email/verify", project, new { token = TokenOf(verify) }), Cancel),
            HttpStatusCode.BadRequest, "auth.email_token_invalid");
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/recovery", project, new { email, redirect_url = AppUrl }), Cancel)).StatusCode);
        var reset = await host.LinkToAsync(mailpit.Mailpit, email, Cancel, count: 2);
        var me = UserOf(await JsonAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/reset", project, new { token = TokenOf(reset), password = NewPassword }), Cancel),
            HttpStatusCode.Created, Cancel));
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithUser(HttpMethod.Post, "/v1/auth/password/change", me.AccessToken, project,
            new { current_password = NewPassword, new_password = "another fine passphrase" }), Cancel)).StatusCode);
        await client.SignInWithPasswordAsync(project, email, Cancel, "another fine passphrase");

        foreach (var expected in new[]
        {
            "orvano.auth.breach_checks result=off",
            "orvano.auth.breach_checks result=breached",
            "orvano.auth.breach_checks result=unavailable",
            "orvano.auth.breach_checks result=clean",
            "orvano.auth.user_sign_ups verification=false",
            "orvano.auth.user_sign_ups verification=true",
            "orvano.auth.user_sign_ins outcome=invalid",
            "orvano.auth.user_sign_ins outcome=throttled",
            "orvano.auth.user_sign_ins outcome=success",
            "orvano.auth.email_tokens.issued kind=verification",
            "orvano.auth.email_tokens.issued kind=password_reset",
            "orvano.auth.email_tokens.used kind=verification result=used",
            "orvano.auth.email_tokens.used kind=verification result=invalid",
            "orvano.auth.email_tokens.used kind=password_reset result=used",
            "orvano.auth.user_password_changes reason=reset",
            "orvano.auth.user_password_changes reason=change",
            "orvano.auth.user_sessions.started method=password",
        })
        {
            Assert.Contains(expected, measured);
        }
    }
}
