using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Auth.UserSessions;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.OAuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>OAuth rows go with their project, with their user and with the daily trim (spec 0022, AC-15; spec 0025, AC-3 and AC-8).</summary>
public sealed class OAuthCleanupTests(PostgresFixture postgres, OidcStubFixture oidc) : IClassFixture<PostgresFixture>, IClassFixture<OidcStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Deleting_a_project_removes_its_providers_flows_and_identities()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        var (other, _) = await client.OAuthProjectAsync(admin, Cancel, "Other");
        foreach (var id in new[] { project, other })
        {
            await client.SaveProvidersAsync(stub, admin, id, Cancel);
            stub.Account = NewAccount();
            await client.SignInWithOAuthAsync(stub, id, "google", Cancel);
            await client.StartOAuthAsync(id, "apple", Pkce.New(), Cancel);
            await client.SignInWithIdTokenAsync(stub, id, "apple", Cancel);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);
        for (var i = 0; i < 4; i++)
        {
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        foreach (var table in new[] { "oauth_providers", "oauth_flows", "user_identities", "used_id_tokens" })
        {
            Assert.Equal([other], (await ColumnAsync(owner, $"SELECT core.typeid('prj', project_id) FROM auth.{table}", Cancel)).Distinct());
        }
    }

    [Fact]
    public async Task Deleting_a_user_removes_its_identities()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        await client.SignInWithOAuthAsync(stub, project, "google", Cancel);
        await client.SignInWithOAuthAsync(stub, project, "apple", Cancel);
        Assert.Equal(2L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_identities", Cancel));

        await ExecuteAsync(owner, "DELETE FROM auth.user_sessions; DELETE FROM auth.users", Cancel);

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_identities", Cancel));
    }

    [Fact]
    public async Task The_trim_deletes_only_expired_flows_and_writes_no_event()
    {
        var stub = oidc.Reset();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel, Settings(stub), services =>
        {
            KeyProbes.Register(services);
            UserProbes.Register(services);
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
        });
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        await client.StartOAuthAsync(project, "google", Pkce.New(), Cancel);
        clock.Advance(TimeSpan.FromMinutes(11));
        await client.StartOAuthAsync(project, "apple", Pkce.New(), Cancel);

        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        await host.EnqueueJobAsync(UserSessionJobs.TrimUserSessions, NoPayload.Value, Cancel);
        for (var i = 0; i < 3; i++)
        {
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        Assert.Equal(["apple"], await ColumnAsync(owner, "SELECT provider FROM auth.oauth_flows", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
    }

    [Fact]
    public async Task The_trim_deletes_used_id_tokens_a_minute_after_they_expire()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        await client.SignInWithIdTokenAsync(stub, project, "google", Cancel);
        await client.SignInWithIdTokenAsync(stub, project, "apple", Cancel);
        await ExecuteAsync(owner, "UPDATE auth.used_id_tokens SET expires_at = now() - interval '30 seconds' WHERE provider = 'apple'", Cancel);
        await ExecuteAsync(owner, "UPDATE auth.used_id_tokens SET expires_at = now() - interval '2 minutes' WHERE provider = 'google'", Cancel);

        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        await host.EnqueueJobAsync(UserSessionJobs.TrimUserSessions, NoPayload.Value, Cancel);
        for (var i = 0; i < 3; i++)
        {
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        Assert.Equal(["apple"], await ColumnAsync(owner, "SELECT provider FROM auth.used_id_tokens", Cancel));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));
    }
}
