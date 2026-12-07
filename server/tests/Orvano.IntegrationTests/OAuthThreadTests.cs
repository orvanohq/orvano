using System.Net;
using static Orvano.IntegrationTests.OAuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>The tracer bullet of spec 0022: a saved provider, a start, the stub's approval, the callback and a session for a new user.</summary>
public sealed class OAuthThreadTests(PostgresFixture postgres, OidcStubFixture oidc) : IClassFixture<PostgresFixture>, IClassFixture<OidcStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("google")]
    [InlineData("apple")]
    public async Task A_first_sign_in_creates_a_verified_user_with_its_identity_and_a_session(string provider)
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);

        var tokens = await client.SignInWithOAuthAsync(stub, project, provider, Cancel);

        var user = tokens.GetProperty("user");
        Assert.Equal(stub.Account.Email, user.GetProperty("email").GetString());
        Assert.True(user.GetProperty("email_verified").GetBoolean());
        Assert.False(user.GetProperty("has_password").GetBoolean());
        var identity = Assert.Single(user.GetProperty("identities").EnumerateArray());
        Assert.Equal(provider, identity.GetProperty("provider").GetString());
        Assert.StartsWith("idn_", identity.GetProperty("id").GetString(), StringComparison.Ordinal);
        Assert.Equal("Ada Lovelace", identity.GetProperty("name").GetString());
        Assert.Equal(provider, tokens.GetProperty("session").GetProperty("sign_in_method").GetString());

        var signedIn = UserOf(tokens);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", signedIn.AccessToken, project), Cancel)).StatusCode);
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows", Cancel));
        Assert.Equal([$"{provider}|true"], await ColumnAsync(owner,
            "SELECT (payload->>'provider') || '|' || (payload->>'new_user') FROM core.outbox_events WHERE type = 'user.identity_linked'", Cancel));
        Assert.Equal([provider], await ColumnAsync(owner, "SELECT payload->>'via' FROM core.outbox_events WHERE type = 'user.email_verified'", Cancel));
        Assert.Equal([stub.Account.Subject], await ColumnAsync(owner, "SELECT subject FROM auth.user_identities", Cancel));
    }

    [Fact]
    public async Task A_second_sign_in_finds_the_same_user_by_its_identity()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);

        var first = UserOf(await client.SignInWithOAuthAsync(stub, project, "google", Cancel));
        var second = UserOf(await client.SignInWithOAuthAsync(stub, project, "google", Cancel));

        Assert.Equal(first.UserId, second.UserId);
        Assert.NotEqual(first.SessionId, second.SessionId);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'user.identity_linked'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
    }
}
