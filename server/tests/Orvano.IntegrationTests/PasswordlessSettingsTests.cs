using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Auth.UserSessions;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// The settings of spec 0021 are checked at startup, its metrics are recorded (AC-14), and its tokens go with their
/// project and with the daily trim (AC-13).
/// </summary>
public sealed class PasswordlessSettingsTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("Auth:Passwordless:MagicLinkLifetime", "00:04:59")]
    [InlineData("Auth:Passwordless:MagicLinkLifetime", "01:00:01")]
    [InlineData("Auth:Passwordless:PasscodeLifetime", "00:04:59")]
    [InlineData("Auth:Passwordless:PasscodeLifetime", "01:00:01")]
    public async Task A_lifetime_out_of_range_stops_startup_and_names_the_setting(string setting, string value)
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

        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);

        // A magic link for a new email; a bad link.
        var linked = NewEmail();
        await client.SendAsync(SendMagicLink(project, linked), Cancel);
        await client.SignInWithMagicLinkAsync(project, TokenOf(await host.LinkToAsync(mailpit.Mailpit, linked, Cancel)), Cancel);
        using (var _ = await client.SendAsync(MagicLinkSignIn(project, "not-a-token"), Cancel))
        {
        }

        // A code for a squatted email: five wrong tries end it; a new one later clears the password.
        var squatted = NewEmail();
        await client.SignUpAsync(project, squatted, Cancel);
        await client.SendAsync(SendPasscode(project, squatted), Cancel);
        var code = await host.CodeToAsync(mailpit.Mailpit, squatted, Cancel);
        for (var i = 0; i < 5; i++)
        {
            using var _ = await client.SendAsync(PasscodeSignIn(project, squatted, code == "000000" ? "000001" : "000000"), Cancel);
        }

        await ExecuteAsync(owner, "UPDATE auth.sign_in_tokens SET created_at = created_at - interval '2 minutes'", Cancel);
        await client.SendAsync(SendPasscode(project, squatted), Cancel);
        await client.SignInWithPasscodeAsync(project, squatted, await host.CodeToAsync(mailpit.Mailpit, squatted, Cancel, count: 2), Cancel);

        foreach (var expected in new[]
        {
            "orvano.auth.email_tokens.issued kind=magic_link",
            "orvano.auth.email_tokens.issued kind=passcode",
            "orvano.auth.email_tokens.used kind=magic_link result=used",
            "orvano.auth.email_tokens.used kind=magic_link result=invalid",
            "orvano.auth.email_tokens.used kind=passcode result=used",
            "orvano.auth.email_tokens.used kind=passcode result=invalid",
            "orvano.auth.passcode_failures result=wrong",
            "orvano.auth.passcode_failures result=exhausted",
            "orvano.auth.passwordless_users_created method=magic_link",
            "orvano.auth.unproven_passwords_cleared",
            "orvano.auth.user_password_changes reason=cleared",
            "orvano.auth.user_sessions.ended reason=password_cleared",
            "orvano.auth.user_sessions.started method=magic_link",
            "orvano.auth.user_sessions.started method=passcode",
        })
        {
            Assert.Contains(expected, measured);
        }
    }

    [Fact]
    public async Task The_trim_deletes_only_expired_sign_in_tokens_and_writes_no_event()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await StartAsync(clock);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var old = NewEmail();
        await client.SendAsync(SendPasscode(project, old), Cancel);
        clock.Advance(TimeSpan.FromMinutes(11));
        var fresh = NewEmail();
        await client.SendAsync(SendMagicLink(project, fresh), Cancel);

        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        await host.EnqueueJobAsync(UserSessionJobs.TrimUserSessions, NoPayload.Value, Cancel);
        for (var i = 0; i < 3; i++)
        {
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        Assert.Equal([fresh], await ColumnAsync(owner, "SELECT email_normalized FROM auth.sign_in_tokens", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
    }

    [Fact]
    public async Task Deleting_a_project_removes_its_sign_in_tokens()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);
        var (project, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var (other, _) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel, "Other");
        foreach (var id in new[] { project, other })
        {
            await client.SendAsync(SendPasscode(id, NewEmail()), Cancel);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);
        for (var i = 0; i < 4; i++)
        {
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        Assert.Equal([other], await ColumnAsync(owner, "SELECT core.typeid('prj', project_id) FROM auth.sign_in_tokens", Cancel));
    }

    private Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync(ManualClock? clock = null) =>
        ProjectTestSupport.StartAsync(postgres, Cancel, null, services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            if (clock is not null)
            {
                Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.Replace(services, Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton<TimeProvider>(clock));
            }
        });
}
