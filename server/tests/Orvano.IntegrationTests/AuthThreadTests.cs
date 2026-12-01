using System.Net;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The tracer bullet of spec 0010: a fresh instance, the claim, a signed in session, and the organization the Projects
/// module makes from <c>instance.claimed</c>, shown on the session.
/// </summary>
public sealed class AuthThreadTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_fresh_instance_is_claimed_and_the_session_shows_the_organization_once_setup_runs()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await PipelineTestHost.Create(owner, settings: Settings(), consumers: false).StartAsync(Cancel);
        await factory.WaitForSetupAsync();
        using var client = factory.Client();

        var before = await JsonAsync(await client.GetAsync("/v1/setup", Cancel), HttpStatusCode.OK, Cancel);
        Assert.False(before.GetProperty("claimed").GetBoolean());

        var session = await factory.ClaimAsync(Cancel);
        Assert.Equal(JsonValueKindNull, session.Body.GetProperty("organization").ValueKind);

        var after = await JsonAsync(await client.GetAsync("/v1/setup", Cancel), HttpStatusCode.OK, Cancel);
        Assert.True(after.GetProperty("claimed").GetBoolean());

        using (var read = await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session), Cancel))
        {
            var body = await JsonAsync(read, HttpStatusCode.OK, Cancel);
            Assert.Equal(JsonValueKindNull, body.GetProperty("organization").ValueKind);
            Assert.Equal(Email, body.GetProperty("account").GetProperty("email").GetString());
            Assert.Equal(session.Csrf, body.GetProperty("csrf_token").GetString());
        }

        await factory.RunSetupPipelineAsync(Cancel);

        using (var read = await client.SendAsync(Request(HttpMethod.Get, "/v1/account/session", session), Cancel))
        {
            var body = await JsonAsync(read, HttpStatusCode.OK, Cancel);
            Assert.Equal(Organization, body.GetProperty("organization").GetProperty("name").GetString());
            Assert.Equal("acme-corp", body.GetProperty("organization").GetProperty("slug").GetString());
            Assert.Equal("admin", body.GetProperty("role").GetString());
        }

        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.members WHERE role = 'admin'", Cancel));
        Assert.Equal(
            ["account.signed_in", "instance.claimed", "member.added", "organization.created"],
            await ColumnAsync(owner, "SELECT action FROM core.audit_events ORDER BY action", Cancel));
    }

    [Fact]
    public async Task Without_a_caller_a_product_endpoint_answers_auth_required_and_the_contract_still_answers()
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var factory = await new OrvanoAppFactory(owner, settings: Settings()).StartAsync(Cancel);
        using var client = factory.Client();

        await ApiTestHost.ProblemAsync(await client.GetAsync("/v1/account/session", Cancel), HttpStatusCode.Unauthorized, "auth.required");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/v1/contract/errors", Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.GetAsync("/v1/nothing_here", Cancel), HttpStatusCode.NotFound, "route.not_found");
    }

    private const System.Text.Json.JsonValueKind JsonValueKindNull = System.Text.Json.JsonValueKind.Null;
}
