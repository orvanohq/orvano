using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>An admin's email, verified and password edits (spec 0027, AC-3, AC-5, AC-6).</summary>
public sealed class UserEditTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private const string NewPassword = "amber kettle window 58";
    private const string Breached = "breached autumn river 11";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Task<long> CountAsync(string owner, string sql) => ScalarAsync<long>(owner, sql, Cancel);

    private static async Task<string> FieldCodeAsync(HttpResponseMessage response, string field)
    {
        var problem = await ApiTestHost.ProblemAsync(response, HttpStatusCode.BadRequest, "request.validation_failed");
        var error = Assert.Single(problem.GetProperty("errors").EnumerateArray());
        Assert.Equal(field, error.GetProperty("field").GetString());
        return error.GetProperty("code").GetString()!;
    }

    // covers: AC-3, AC-5
    [Fact]
    public async Task An_email_change_unverifies_spends_the_links_of_both_addresses_and_keeps_the_rules_on_email_and_verified()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        var moved = NewEmail();
        var user = UserOf(await client.SignUpAsync(project, email, Cancel)).UserId;
        var taken = await client.CreateUserIdAsync(key, project, Cancel, NewEmail());
        var takenEmail = (await JsonAsync(await client.SendAsync(WithKey(HttpMethod.Get, $"/v1/users/{taken}", key, project), Cancel), HttpStatusCode.OK, Cancel))
            .GetProperty("email").GetString()!;

        // An admin's verified keeps the password set before it.
        var verified = await JsonAsync(await client.UpdateUserAsync(key, project, user, new { email_verified = true }, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(verified.GetProperty("email_verified").GetBoolean());
        Assert.True(verified.GetProperty("has_password").GetBoolean());

        // A reset link to the old address and a magic link to the new one, both pending.
        Assert.Equal(HttpStatusCode.Accepted,
            (await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/recovery", project, new { email, redirect_url = AppUrl }), Cancel)).StatusCode);
        var reset = TokenOf(await host.LinkToAsync(mailpit.Mailpit, email, Cancel));
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(SendMagicLink(project, moved), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(SendPasscode(project, email), Cancel)).StatusCode);
        Assert.Equal(2L, await CountAsync(owner, "SELECT count(*) FROM auth.sign_in_tokens"));

        // The checks: a bad address, a taken one, removing the email of a user with a password.
        Assert.Equal("invalid_format", await FieldCodeAsync(await client.UpdateUserAsync(key, project, user, new { email = "not an email" }, Cancel), "email"));
        await ApiTestHost.ProblemAsync(await client.UpdateUserAsync(key, project, user, new { email = takenEmail.ToUpperInvariant() }, Cancel), HttpStatusCode.Conflict, "user.email_taken");
        Assert.Equal("password_needs_email", await FieldCodeAsync(await client.UpdateUserAsync(key, project, user, new { email = (string?)null }, Cancel), "email"));
        Assert.Equal(0L, await CountAsync(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user.updated' AND payload->'changed' ? 'email'"));

        var changed = await JsonAsync(await client.UpdateUserAsync(key, project, user, new { email = moved }, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(moved, changed.GetProperty("email").GetString());
        Assert.False(changed.GetProperty("email_verified").GetBoolean());
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/reset", project, new { token = reset, password = NewPassword }), Cancel),
            HttpStatusCode.BadRequest, "auth.email_token_invalid");
        Assert.Equal(0L, await CountAsync(owner, "SELECT count(*) FROM auth.sign_in_tokens"));
        Assert.Equal(0L, await CountAsync(owner, "SELECT count(*) FROM auth.email_tokens"));

        // The event names the field, the audit row says only that the email changed.
        var payload = JsonDocument.Parse((await ColumnAsync(owner,
            "SELECT payload::text FROM core.outbox_events WHERE type = 'user.updated' AND payload->'changed' ? 'email'", Cancel)).Single()).RootElement;
        Assert.Equal(["email", "email_verified"], payload.GetProperty("changed").EnumerateArray().Select(e => e.GetString()));
        var diff = (await ColumnAsync(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'user.updated' ORDER BY occurred_at DESC LIMIT 1", Cancel)).Single();
        Assert.Contains("\"email_changed\": true", diff, StringComparison.Ordinal);
        Assert.DoesNotContain(moved, diff, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(email, diff, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0L, await CountAsync(owner, "SELECT count(*) FROM core.outbox_events WHERE type IN ('user.email_verified', 'user.password_changed')"));

        // The same body with verified true keeps it verified.
        var both = await JsonAsync(await client.UpdateUserAsync(key, project, user, new { email = NewEmail(), email_verified = true }, Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(both.GetProperty("email_verified").GetBoolean());

        // With no password the email can go, and then verified and a password need one.
        var bare = await JsonAsync(await client.UpdateUserAsync(key, project, user, new { email = (string?)null, password = (string?)null }, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(JsonValueKind.Null, bare.GetProperty("email").ValueKind);
        Assert.False(bare.GetProperty("has_password").GetBoolean());
        Assert.Equal("email_required", await FieldCodeAsync(await client.UpdateUserAsync(key, project, user, new { email_verified = true }, Cancel), "email_verified"));
        Assert.Equal("email_required", await FieldCodeAsync(await client.UpdateUserAsync(key, project, user, new { password = NewPassword }, Cancel), "password"));
    }

    // covers: AC-3, AC-6
    [Fact]
    public async Task Setting_or_clearing_a_password_ends_every_session_with_its_reason_and_a_dry_run_writes_nothing()
    {
        var range = new FakeRangeHandler { Answer = (_, _) => Task.FromResult(FakeRangeHandler.Listing(Breached)) };
        var (host, owner, admin) = await StartAsync(postgres, Cancel, BreachTestSupport.On(), services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            services.UseFakeRange(range);
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var email = NewEmail();
        range.Answer = (_, _) => Task.FromResult(FakeRangeHandler.Range());
        var first = UserOf(await client.SignUpAsync(project, email, Cancel));
        await client.SignInWithPasswordAsync(project, email, Cancel);
        range.Answer = (_, _) => Task.FromResult(FakeRangeHandler.Listing(Breached));

        Assert.Equal("breached", await FieldCodeAsync(await client.UpdateUserAsync(key, project, first.UserId, new { password = Breached }, Cancel), "password"));
        Assert.Equal("too_short", await FieldCodeAsync(await client.UpdateUserAsync(key, project, first.UserId, new { password = "short" }, Cancel), "password"));

        // A dry run checks, writes nothing and ends nothing.
        var dry = WithKey(HttpMethod.Patch, $"/v1/users/{first.UserId}", key, project, new { password = NewPassword });
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var envelope = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(200, envelope.GetProperty("status").GetInt32());
        Assert.Equal(2L, await CountAsync(owner, "SELECT count(*) FROM auth.user_sessions"));
        Assert.Equal(0L, await CountAsync(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user.updated'"));

        var set = await JsonAsync(await client.UpdateUserAsync(key, project, first.UserId, new { password = NewPassword }, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(JsonValueKind.String, set.GetProperty("password_changed_at").ValueKind);
        Assert.Equal(0L, await CountAsync(owner, "SELECT count(*) FROM auth.user_sessions"));
        Assert.Equal(2L, await CountAsync(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user_session.ended' AND payload->>'reason' = 'password_set' AND actor_type = 'api_key'"));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, first.RefreshToken), Cancel), HttpStatusCode.Unauthorized, "auth.refresh_token_invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = UserPassword }), Cancel),
            HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        await client.SignInWithPasswordAsync(project, email, Cancel, NewPassword);
        Assert.Contains("\"password\": \"set\"", (await ColumnAsync(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'user.updated'", Cancel)).Single(),
            StringComparison.Ordinal);

        var cleared = await JsonAsync(await client.UpdateUserAsync(key, project, first.UserId, new { password = (string?)null }, Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(cleared.GetProperty("has_password").GetBoolean());
        Assert.Equal(1L, await CountAsync(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user_session.ended' AND payload->>'reason' = 'password_cleared'"));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = NewPassword }), Cancel),
            HttpStatusCode.Unauthorized, "auth.invalid_credentials");

        // Nothing in a log, an event or an audit row holds the passwords.
        var rows = string.Join('\n', await ColumnAsync(owner, "SELECT payload::text FROM core.outbox_events UNION ALL SELECT diff::text FROM core.audit_events", Cancel));
        foreach (var secret in new[] { NewPassword, Breached })
        {
            Assert.DoesNotContain(secret, rows, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, host.Logs.AllText, StringComparison.Ordinal);
        }
    }
}
