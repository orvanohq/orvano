using System.Diagnostics.Metrics;
using Npgsql;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>The organization made after the claim, its repair, the host commands and the trim job (spec 0010, AC-4, AC-15, AC-18).</summary>
public sealed class OrganizationSetupTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Running_the_consumer_and_the_job_twice_makes_one_organization_and_one_admin()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await Host(owner);
        await factory.ClaimAsync(Cancel);

        await factory.RunSetupPipelineAsync(Cancel);
        // The same claim again, as a redelivery would bring it: the job must make nothing more.
        await factory.EnqueueJobAsync(Orvano.Modules.Projects.Setup.SetupJobs.SetupOrganization, new Wire.Events.InstanceClaimed(Wire.Ids.AccountId.From(await ScalarAsync<Guid>(owner, "SELECT id FROM auth.accounts", Cancel)), Organization), Cancel);
        await factory.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.organizations", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.members", Cancel));
        Assert.Equal(["member.added", "organization.created"], await ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE type IN ('member.added', 'organization.created') ORDER BY type", Cancel));
        Assert.Equal(["system"], await ColumnAsync(owner, "SELECT DISTINCT actor_type FROM core.audit_events WHERE action IN ('member.added', 'organization.created')", Cancel));
    }

    [Fact]
    public async Task A_claim_whose_job_never_ran_is_set_up_by_the_next_start_and_an_organization_without_member_is_repaired()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using (var first = await Host(owner))
        {
            await first.ClaimAsync(Cancel);
        }

        // The job of the first start is lost; an organization exists without the admin member.
        await ExecuteAsync(owner, "DELETE FROM core.jobs", Cancel);
        var organization = await SeedOrganizationAsync(owner, Cancel);

        await using var second = await Host(owner);
        await second.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.organizations", Cancel));
        Assert.Equal(organization.Value, await ScalarAsync<Guid>(owner, "SELECT organization_id FROM projects.members WHERE role = 'admin'", Cancel));
    }

    // AC-4: the setup job died (its retries ran out); a new start queues it again despite the dead job's dedupe key.
    [Fact]
    public async Task A_claim_whose_setup_job_was_made_dead_is_repaired_by_the_next_start()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using (var first = await Host(owner))
        {
            await first.ClaimAsync(Cancel);
            await first.Relay().RelayOnceAsync(Cancel);
            await first.Consumers().RunConsumerOnceAsync("projects_setup", Cancel);
        }

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'projects.setup_organization'", Cancel));
        await ExecuteAsync(owner, "UPDATE core.jobs SET state = 'dead', dead_at = now() WHERE kind = 'projects.setup_organization'", Cancel);

        await using var second = await Host(owner);
        using var client = second.Client();
        var session = await second.SignInAsync(Cancel);
        var before = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session), Cancel), System.Net.HttpStatusCode.OK, Cancel);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, before.GetProperty("organization").ValueKind);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.jobs WHERE kind = 'projects.setup_organization' AND state = 'queued'", Cancel));

        await second.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.organizations", Cancel));
        Assert.Equal(["admin"], await ColumnAsync(owner, "SELECT role FROM projects.members", Cancel));
        var after = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session), Cancel), System.Net.HttpStatusCode.OK, Cancel);
        Assert.Equal("acme-corp", after.GetProperty("organization").GetProperty("slug").GetString());
        Assert.Equal("admin", after.GetProperty("role").GetString());
    }

    [Fact]
    public async Task The_reset_command_sets_a_password_ends_sessions_and_clears_the_lock()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await Host(owner);
        await factory.ClaimAsync(Cancel);
        await ExecuteAsync(owner, "INSERT INTO auth.sign_in_failures (email_key, failures, window_started_at, locked_until) VALUES ('admin@orvano.example.com', 5, now(), now() + interval '15 minutes')", Cancel);
        const string NewPassword = "reset on the server 123";

        var (code, output, error) = await RunAccountCommandAsync(owner, ["account", "reset-password", "--email", "ADMIN@orvano.example.com", "--password-stdin"], NewPassword);

        Assert.Equal(0, code);
        Assert.DoesNotContain(NewPassword, output + error, StringComparison.Ordinal);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.sign_in_failures", Cancel));
        Assert.Equal(["system"], await ColumnAsync(owner, "SELECT actor_type FROM core.audit_events WHERE action = 'account.password_reset'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'account.password_reset'", Cancel));
        await factory.SignInAsync(Cancel, password: NewPassword);
    }

    [Fact]
    public async Task The_reset_command_says_so_when_the_account_was_deleted_while_the_password_was_typed()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await Host(owner);
        await factory.ClaimAsync(Cancel);

        var (code, output, error) = await RunAccountCommandAsync(owner, ["account", "reset-password", "--email", Email, "--password-stdin"], "a long enough password",
            whileTyping: () =>
            {
                using var connection = new NpgsqlConnection(owner);
                connection.Open();
                using var delete = new NpgsqlCommand("DELETE FROM auth.accounts", connection);
                Assert.Equal(1, delete.ExecuteNonQuery());
            });

        Assert.Equal((1, ""), (code, output));
        Assert.Contains("Nothing was changed.", error, StringComparison.Ordinal);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'account.password_reset'", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'account.password_reset'", Cancel));
    }

    [Fact]
    public async Task The_commands_refuse_bad_input_unknown_emails_and_an_empty_database_and_list_accounts()
    {
        var empty = await postgres.CreateDatabaseAsync();
        Assert.Equal(2, (await RunAccountCommandAsync(empty, ["account", "list"], null)).Code);

        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await Host(owner);
        await factory.ClaimAsync(Cancel);

        var unknown = await RunAccountCommandAsync(owner, ["account", "reset-password", "--email", "nobody@orvano.example.com", "--password-stdin"], "a long enough password");
        Assert.Equal(1, unknown.Code);
        Assert.DoesNotContain("admin@", unknown.Error, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(2, (await RunAccountCommandAsync(owner, ["account", "reset-password", "--email", Email, "--password-stdin"], "short")).Code);
        Assert.Equal(2, (await RunAccountCommandAsync(owner, ["account", "reset-password", "--email", Email], "a long enough password")).Code);
        Assert.Equal(2, (await RunAccountCommandAsync(owner, ["account", "rename"], null)).Code);

        var list = await RunAccountCommandAsync(owner, ["account", "list"], null);
        Assert.Equal(0, list.Code);
        Assert.Matches($"^EMAIL +NAME +CREATED\\n{Email} +{Name} +\\d{{4}}-\\d\\d-\\d\\dT\\d\\d:\\d\\d:\\d\\dZ\\n$", list.Output.Replace("\r", "", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_trim_job_deletes_ended_sessions_old_counters_and_long_expired_invitations_and_the_meter_counts()
    {
        var clock = new ManualClock();
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await Host(owner, clock);
        var measured = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "Orvano.Auth")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, _, _) => measured.Add(instrument.Name));
        listener.SetMeasurementEventCallback<double>((instrument, _, _, _) => measured.Add(instrument.Name));
        listener.Start();
        var admin = await factory.ClaimAsAdminAsync(Cancel);

        // Spec 0011, AC-15 and AC-18: three invitations, one expired 31 days ago, one 29 days ago, one live; a role denial.
        using (var client = factory.Client())
        {
            foreach (var email in new[] { "gone@orvano.example.com", "recent@orvano.example.com", "live@orvano.example.com" })
            {
                await client.InviteAsync(admin, email, "viewer", Cancel);
            }

            await ApiTestHost.ProblemAsync(
                await client.SendAsync(ApiTestHost.Request(HttpMethod.Get, "/v1/invitations", actor: ApiTestHost.NewAccount(), role: "viewer"), Cancel),
                System.Net.HttpStatusCode.Forbidden, "auth.role_required");
        }

        await ExecuteAsync(owner, "UPDATE auth.invitations SET expires_at = $1::timestamptz - interval '31 days' WHERE email_normalized = 'gone@orvano.example.com'", Cancel, clock.GetUtcNow());
        await ExecuteAsync(owner, "UPDATE auth.invitations SET expires_at = $1::timestamptz - interval '29 days' WHERE email_normalized = 'recent@orvano.example.com'", Cancel, clock.GetUtcNow());

        await ExecuteAsync(owner, """
            INSERT INTO auth.account_sessions (id, account_id, token_hash, created_at, last_seen_at, expires_at)
            SELECT gen_random_uuid(), id, sha256(gen_random_uuid()::text::bytea), $1::timestamptz - interval '40 days', $1::timestamptz - interval '1 day', $1::timestamptz - interval '10 days' FROM auth.accounts
            """, Cancel, clock.GetUtcNow());
        await ExecuteAsync(owner, """
            INSERT INTO auth.sign_in_failures (email_key, failures, window_started_at)
            VALUES ('old@orvano.example.com', 2, $1::timestamptz - interval '3 days'), ('new@orvano.example.com', 2, $1::timestamptz)
            """, Cancel, clock.GetUtcNow());
        using (var client = factory.Client())
        {
            // A failed sign in: a fresh counter for the admin's email, and a sign in metric.
            using var failed = await client.PostAsync("/v1/account/sessions", System.Net.Http.Json.JsonContent.Create(new { email = Email, password = "wrong password here" }), Cancel);
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, failed.StatusCode);
        }

        await factory.EnqueueJobAsync(Orvano.Modules.Auth.Sessions.AuthJobs.TrimSessions, Orvano.Infrastructure.Pipeline.NoPayload.Value, Cancel).ContinueWith(_ => { }, Cancel);
        await factory.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.account_sessions", Cancel));
        Assert.Equal(["admin@orvano.example.com", "new@orvano.example.com"], await ColumnAsync(owner, "SELECT email_key FROM auth.sign_in_failures ORDER BY 1", Cancel));
        Assert.Contains("orvano.auth.claims", measured);
        Assert.Contains("orvano.auth.sign_ins", measured);
        Assert.Contains("orvano.auth.password_hash.duration", measured);
        Assert.Contains("orvano.auth.sessions.ended", measured);
        Assert.Equal(["live@orvano.example.com", "recent@orvano.example.com"], await ColumnAsync(owner, "SELECT email_normalized FROM auth.invitations ORDER BY 1", Cancel));
        Assert.Contains("orvano.auth.invitations", measured);
        Assert.Contains("orvano.auth.role_denied", measured);
    }

    [Fact]
    public async Task A_password_on_stdin_ending_in_crlf_loses_its_line_ending()
    {
        // Review 2026-12-01 nit: input from a Windows file ends lines with CRLF.
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await Host(owner);
        await factory.ClaimAsync(Cancel);

        var (code, _, _) = await RunAccountCommandAsync(owner, ["account", "reset-password", "--email", Email, "--password-stdin"], "a windows line ending\r\n");

        Assert.Equal(0, code);
        await factory.SignInAsync(Cancel, password: "a windows line ending");
    }

    private static async Task<OrvanoAppFactory> Host(string owner, ManualClock? clock = null) =>
        await PipelineTestHost.Create(owner, settings: Settings(), clock: clock, consumers: false).StartAsync(Cancel);
}
