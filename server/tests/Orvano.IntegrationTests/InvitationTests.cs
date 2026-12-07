using System.Net;
using System.Text.Json;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Creating, reading, listing and revoking invitations (spec 0011, AC-4, AC-5, AC-13).</summary>
public sealed class InvitationTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string GraceEmail = "Grace@Orvano.Example.com";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_admin_invites_and_gets_a_one_time_link_and_only_the_token_hash_is_stored()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();

        using var response = await client.SendAsync(Request(HttpMethod.Post, "/v1/invitations", admin, new { email = GraceEmail, role = "developer" }), Cancel);
        var body = await JsonAsync(response, HttpStatusCode.Created, Cancel);

        var id = body.GetProperty("id").GetString()!;
        Assert.StartsWith("inv_", id, StringComparison.Ordinal);
        Assert.Equal($"/v1/invitations/{id}", response.Headers.Location!.OriginalString);
        Assert.Equal(GraceEmail, body.GetProperty("email").GetString());
        Assert.Equal("developer", body.GetProperty("role").GetString());
        Assert.Equal(admin.AccountId, body.GetProperty("invited_by").GetProperty("account_id").GetString());
        Assert.Equal(Name, body.GetProperty("invited_by").GetProperty("name").GetString());
        Assert.False(body.GetProperty("replaced").GetBoolean());
        Assert.False(body.GetProperty("expired").GetBoolean());
        var token = body.GetProperty("token").GetString()!;
        Assert.Equal(43, token.Length);
        Assert.Equal($"{OrvanoAppFactory.TestPublicUrl}/console/invite/#{token}", body.GetProperty("accept_url").GetString());
        var expires = body.GetProperty("expires_at").GetDateTimeOffset();
        Assert.InRange(expires - body.GetProperty("created_at").GetDateTimeOffset(), TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1), TimeSpan.FromDays(7) + TimeSpan.FromSeconds(1));

        var stored = await ScalarAsync<byte[]>(owner, "SELECT token_hash FROM auth.invitations", Cancel);
        Assert.Equal(32, stored!.Length);
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(token)), stored);
        Assert.Equal(["grace@orvano.example.com"], await ColumnAsync(owner, "SELECT email_normalized FROM auth.invitations", Cancel));
        Assert.Equal(["invitation.created"], await ColumnAsync(owner, "SELECT type FROM core.outbox_events WHERE type LIKE 'invitation.%'", Cancel));
        Assert.Equal(["invitation"], await ColumnAsync(owner, "SELECT target_type FROM core.audit_events WHERE action = 'invitation.created'", Cancel));

        var one = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, $"/v1/invitations/{id}", admin), Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(id, one.GetProperty("id").GetString());
        Assert.False(one.TryGetProperty("token", out _));
    }

    [Fact]
    public async Task Inviting_an_email_that_has_an_account_answers_email_taken()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();

        var problem = await ApiTestHost.ProblemAsync(
            await client.SendAsync(Request(HttpMethod.Post, "/v1/invitations", admin, new { email = Email.ToUpperInvariant(), role = "viewer" }), Cancel),
            HttpStatusCode.Conflict, "invitation.email_taken");
        Assert.Contains("try again in a minute", problem.GetProperty("hint").GetString(), StringComparison.Ordinal);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.invitations", Cancel));
    }

    [Fact]
    public async Task Inviting_the_same_email_again_replaces_the_invitation_and_kills_the_old_link()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var first = await client.InviteAsync(admin, GraceEmail, "viewer", Cancel);

        using var response = await client.SendAsync(Request(HttpMethod.Post, "/v1/invitations", admin, new { email = "grace@orvano.example.com", role = "admin" }), Cancel);
        var second = await JsonAsync(response, HttpStatusCode.Created, Cancel);

        Assert.Equal(first.Id, second.GetProperty("id").GetString());
        Assert.True(second.GetProperty("replaced").GetBoolean());
        Assert.Equal("admin", second.GetProperty("role").GetString());
        Assert.NotEqual(first.Token, second.GetProperty("token").GetString());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.invitations", Cancel));
        Assert.Equal(["true"], await ColumnAsync(owner, "SELECT payload->>'replaced' FROM core.outbox_events WHERE type = 'invitation.created' ORDER BY seq DESC LIMIT 1", Cancel));
        await ApiTestHost.ProblemAsync(await client.SendAsync(Preview(first.Token), Cancel), HttpStatusCode.NotFound, "invitation.invalid");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Preview(second.GetProperty("token").GetString()!), Cancel)).StatusCode);
    }

    [Fact]
    public async Task Two_first_invites_of_one_email_at_once_leave_one_invitation()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;

        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(async i =>
        {
            using var client = host.Client();
            using var response = await client.SendAsync(Request(HttpMethod.Post, "/v1/invitations", admin, new { email = GraceEmail, role = "viewer" }), Cancel);
            return response.StatusCode;
        }));

        Assert.All(answers, status => Assert.Equal(HttpStatusCode.Created, status));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.invitations", Cancel));
    }

    [Fact]
    public async Task An_invite_racing_an_accept_for_one_email_never_leaves_an_invitation_for_an_account()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        for (var round = 0; round < 3; round++)
        {
            var email = $"race{round}@orvano.example.com";
            using var client = host.Client();
            var invitation = await client.InviteAsync(admin, email, "viewer", Cancel);

            using var acceptClient = host.Client();
            using var inviteClient = host.Client();
            await Task.WhenAll(
                acceptClient.SendAsync(Accept(invitation.Token), Cancel),
                inviteClient.SendAsync(Request(HttpMethod.Post, "/v1/invitations", admin, new { email, role = "developer" }), Cancel));

            var accounts = await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.accounts WHERE email_normalized = $1", Cancel, email);
            var invitations = await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.invitations WHERE email_normalized = $1", Cancel, email);
            Assert.Equal(1L, accounts + invitations);
        }
    }

    [Fact]
    public async Task The_list_shows_every_invitation_oldest_first_with_expired_ones_marked()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        await client.InviteAsync(admin, "old@orvano.example.com", "viewer", Cancel);
        await client.InviteAsync(admin, "new@orvano.example.com", "developer", Cancel);
        await ExecuteAsync(owner, "UPDATE auth.invitations SET expires_at = now() - interval '1 hour' WHERE email_normalized = 'old@orvano.example.com'", Cancel);

        var first = await JsonAsync(await client.SendAsync(Request(HttpMethod.Get, "/v1/invitations?limit=1", admin), Cancel), HttpStatusCode.OK, Cancel);
        var old = Assert.Single(first.GetProperty("data").EnumerateArray());
        Assert.Equal("old@orvano.example.com", old.GetProperty("email").GetString());
        Assert.True(old.GetProperty("expired").GetBoolean());
        var second = await JsonAsync(
            await client.SendAsync(Request(HttpMethod.Get, $"/v1/invitations?limit=1&cursor={first.GetProperty("next_cursor").GetString()}", admin), Cancel), HttpStatusCode.OK, Cancel);
        var fresh = Assert.Single(second.GetProperty("data").EnumerateArray());
        Assert.Equal("new@orvano.example.com", fresh.GetProperty("email").GetString());
        Assert.False(fresh.GetProperty("expired").GetBoolean());
        Assert.Equal(Name, fresh.GetProperty("invited_by").GetProperty("name").GetString());
    }

    [Fact]
    public async Task Revoking_kills_the_link_and_an_unknown_id_is_not_found()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();
        var invitation = await client.InviteAsync(admin, GraceEmail, "viewer", Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/invitations/{invitation.Id}", admin), Cancel)).StatusCode);

        await ApiTestHost.ProblemAsync(await client.SendAsync(Preview(invitation.Token), Cancel), HttpStatusCode.NotFound, "invitation.invalid");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Delete, $"/v1/invitations/{invitation.Id}", admin), Cancel), HttpStatusCode.NotFound, "invitation.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Get, $"/v1/invitations/{invitation.Id}", admin), Cancel), HttpStatusCode.NotFound, "invitation.not_found");
        Assert.Equal(["admin"], await ColumnAsync(owner, "SELECT payload->>'reason' FROM core.outbox_events WHERE type = 'invitation.revoked'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE action = 'invitation.revoked' AND diff->'before'->>'role' = 'viewer'", Cancel));
    }

    [Fact]
    public async Task A_dry_run_invite_makes_nothing_and_shows_no_token()
    {
        var (host, owner, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();

        using var request = Request(HttpMethod.Post, "/v1/invitations", admin, new { email = GraceEmail, role = "viewer" });
        request.Headers.Add("Orvano-Dry-Run", "true");
        var answer = await JsonAsync(await client.SendAsync(request, Cancel), HttpStatusCode.OK, Cancel);
        Assert.Equal(201, answer.GetProperty("status").GetInt32());
        var body = answer.GetProperty("result");

        Assert.Equal(JsonValueKind.Null, body.GetProperty("token").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("accept_url").ValueKind);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.invitations", Cancel));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type LIKE 'invitation.%'", Cancel));

        var invitation = await client.InviteAsync(admin, GraceEmail, "viewer", Cancel);
        using var revoke = Request(HttpMethod.Delete, $"/v1/invitations/{invitation.Id}", admin);
        revoke.Headers.Add("Orvano-Dry-Run", "true");
        Assert.Equal(204, (await JsonAsync(await client.SendAsync(revoke, Cancel), HttpStatusCode.OK, Cancel)).GetProperty("status").GetInt32());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.invitations", Cancel));
    }

    [Fact]
    public async Task A_bad_email_or_role_is_a_field_error()
    {
        var (host, _, admin) = await StartAsync();
        await using var _h = host;
        using var client = host.Client();

        var problem = await ApiTestHost.ProblemAsync(
            await client.SendAsync(Request(HttpMethod.Post, "/v1/invitations", admin, new { email = "nope", role = "owner" }), Cancel),
            HttpStatusCode.BadRequest, "request.validation_failed");
        Assert.Equal(["email", "role"], problem.GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("field").GetString()));
    }

    private async Task<(OrvanoAppFactory Host, string Owner, TestSession Admin)> StartAsync()
    {
        var owner = await postgres.CreateDatabaseAsync();
        var host = await PipelineTestHost.Create(owner, settings: Settings(), consumers: false).StartAsync(Cancel);
        return (host, owner, await host.ClaimAsAdminAsync(Cancel));
    }
}
