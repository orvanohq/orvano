using System.Net;
using System.Text.Json;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.EmailLinkTestSupport;
using static Orvano.IntegrationTests.KeyTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Deleting a user and what it takes with it (spec 0027, AC-8).</summary>
public sealed class UserDeleteTests(PostgresFixture postgres, MailpitFixture mailpit) : IClassFixture<PostgresFixture>, IClassFixture<MailpitFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Task<long> CountAsync(string owner, string sql) => ScalarAsync<long>(owner, sql, Cancel);

    private static async Task AddMessageAsync(string owner, string project, string to, string? user)
    {
        await ExecuteAsync(owner, """
            INSERT INTO email.messages (id, project_id, kind, to_address, user_id, status, attempts, created_at, updated_at, sent_at)
            VALUES ($1, $2, 'magic_link', $3, $4, 'sent', 1, now(), now(), now())
            """, Cancel, EmailId.New().Value, ProjectId.Parse(project, null).Value, to, user is null ? (object)DBNull.Value : UserId.Parse(user, null).Value);
    }

    // covers: AC-8
    [Fact]
    public async Task A_delete_takes_the_sessions_links_counters_and_email_rows_and_a_new_sign_up_makes_a_new_user()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.Consumers().RunConsumerOnceAsync("email_users", Cancel);
        var (project, key) = await client.LinkProjectAsync(admin, mailpit.Mailpit, Cancel);
        var email = NewEmail();
        var user = UserOf(await client.SignUpAsync(project, email, Cancel)).UserId;
        await client.SignInWithPasswordAsync(project, email, Cancel);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_in", project, new { email, password = "wrong horse battery 9" }), Cancel),
            HttpStatusCode.Unauthorized, "auth.invalid_credentials");
        Assert.Equal(HttpStatusCode.Accepted, (await client.SendAsync(SendMagicLink(project, email), Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted,
            (await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/recovery", project, new { email, redirect_url = AppUrl }), Cancel)).StatusCode);
        var other = NewEmail();
        await AddMessageAsync(owner, project, email.ToUpperInvariant(), null);
        await AddMessageAsync(owner, project, "someone@else.example.com", user);
        await AddMessageAsync(owner, project, other, null);
        var messagesBefore = await CountAsync(owner, "SELECT count(*) FROM email.messages");

        // A dry run answers what the delete would and removes nothing.
        var dry = WithKey(HttpMethod.Delete, $"/v1/users/{user}", key, project);
        dry.Headers.Add("Orvano-Dry-Run", "true");
        var envelope = await JsonAsync(await client.SendAsync(dry, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(204, envelope.GetProperty("status").GetInt32());
        Assert.Equal(1L, await CountAsync(owner, "SELECT count(*) FROM auth.users"));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(WithKey(HttpMethod.Delete, $"/v1/users/{user}", key, project), Cancel)).StatusCode);
        foreach (var table in new[] { "auth.users", "auth.user_sessions", "auth.email_tokens", "auth.sign_in_tokens", "auth.user_sign_in_failures" })
        {
            Assert.Equal(0L, await CountAsync(owner, $"SELECT count(*) FROM {table}"));
        }

        Assert.Equal(0L, await CountAsync(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user_session.ended'"));
        var payload = JsonDocument.Parse((await ColumnAsync(owner, "SELECT payload::text FROM core.outbox_events WHERE type = 'user.deleted'", Cancel)).Single()).RootElement;
        Assert.Equal(user, payload.GetProperty("user_id").GetString());
        Assert.Equal(email, payload.GetProperty("email").GetString());
        Assert.Equal(2, payload.GetProperty("sessions_ended").GetInt32());
        var diff = (await ColumnAsync(owner, "SELECT diff::text FROM core.audit_events WHERE action = 'user.deleted'", Cancel)).Single();
        Assert.Contains("sessions_ended", diff, StringComparison.Ordinal);
        Assert.DoesNotContain(email, diff, StringComparison.OrdinalIgnoreCase);

        // The Email module forgets the user's rows: by ID, and by address ignoring case; the others stay.
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("email_users", Cancel);
        Assert.Equal(3L, messagesBefore);
        Assert.Equal(1L, await CountAsync(owner, "SELECT count(*) FROM email.messages"));
        Assert.Equal(1L, await CountAsync(owner, $"SELECT count(*) FROM email.messages WHERE to_address = '{other}'"));
        Assert.Equal(0L, await CountAsync(owner, $"SELECT count(*) FROM email.messages WHERE lower(to_address) = '{email}'"));

        // Gone is gone; the same email signs up as someone new.
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithKey(HttpMethod.Delete, $"/v1/users/{user}", key, project), Cancel), HttpStatusCode.NotFound, "user.not_found");
        Assert.NotEqual(user, UserOf(await client.SignUpAsync(project, email, Cancel)).UserId);
    }

    // covers: AC-8, AC-16
    [Fact]
    public async Task The_console_twin_deletes_for_a_developer_and_refuses_a_viewer()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var user = await client.CreateUserIdAsync(key, project, Cancel);
        var (_, viewer) = await host.JoinAsync(admin, "viewer", Cancel);

        await ApiTestHost.ProblemAsync(await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/auth/users/{user}", viewer, project), Cancel),
            HttpStatusCode.Forbidden, "auth.role_required");
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(InProject(HttpMethod.Delete, $"/v1/auth/users/{user}", admin, project), Cancel)).StatusCode);
        Assert.Equal(1L, await CountAsync(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'user.deleted' AND actor_type = 'account'"));
        Assert.Equal(JsonValueKind.Null,
            JsonDocument.Parse((await ColumnAsync(owner, "SELECT payload::text FROM core.outbox_events WHERE type = 'user.deleted'", Cancel)).Single()).RootElement.GetProperty("email").ValueKind);
    }
}
