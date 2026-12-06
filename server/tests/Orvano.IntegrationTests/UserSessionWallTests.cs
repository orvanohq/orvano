using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Database;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Users and sessions behind the project wall, the one lookup across projects, and project deletion (spec 0016, AC-18).</summary>
public sealed class UserSessionWallTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task With_project_a_set_the_app_login_sees_none_of_project_bs_users_or_sessions_and_public_cannot_run_the_lookup()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var (a, keyA) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (b, keyB) = await client.ProjectWithKeyAsync(admin, Cancel, "Other");
        await client.SignedInUserAsync(keyA, a, Cancel);
        await client.SignedInUserAsync(keyB, b, Cancel);
        await client.SignedInUserAsync(keyB, b, Cancel);

        await using var connection = await host.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        await using (var set = new NpgsqlCommand("SELECT set_config('orvano.project_id', $1, true)", connection, transaction))
        {
            set.Parameters.AddWithValue(Wire.Ids.ProjectId.Parse(a, null).Value.ToString());
            await set.ExecuteNonQueryAsync(Cancel);
        }

        foreach (var table in new[] { "auth.users", "auth.user_sessions" })
        {
            await using var count = new NpgsqlCommand($"SELECT count(*), count(*) FILTER (WHERE core.typeid('prj', project_id) = $1) FROM {table}", connection, transaction);
            count.Parameters.AddWithValue(a);
            await using var reader = await count.ExecuteReaderAsync(Cancel);
            Assert.True(await reader.ReadAsync(Cancel));
            Assert.Equal(1L, reader.GetInt64(0));
            Assert.Equal(1L, reader.GetInt64(1));
        }

        await transaction.RollbackAsync(Cancel);

        var app = host.Services.GetRequiredService<DatabaseLogins>().AppUser;
        Assert.False(await ScalarAsync<bool>(owner, "SELECT has_function_privilege('public', 'auth.find_user_session(bytea)', 'EXECUTE')", Cancel));
        Assert.True(await ScalarAsync<bool>(owner, "SELECT has_function_privilege($1, 'auth.find_user_session(bytea)', 'EXECUTE')", Cancel, app));
    }

    [Fact]
    public async Task Deleting_a_project_removes_its_users_and_sessions_and_its_tokens_stop_working()
    {
        var (host, owner, admin) = await StartWithUsersAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);
        var (project, key) = await client.ProjectWithKeyAsync(admin, Cancel);
        var (other, otherKey) = await client.ProjectWithKeyAsync(admin, Cancel, "Other");
        var user = await client.SignedInUserAsync(key, project, Cancel);
        var kept = await client.SignedInUserAsync(otherKey, other, Cancel);

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        await ApiTestHost.ProblemAsync(await client.SendAsync(Refresh(project, user.RefreshToken), Cancel), HttpStatusCode.NotFound, "project.not_found");
        await ApiTestHost.ProblemAsync(await client.SendAsync(WithUser(HttpMethod.Get, "/v1/test/users/whoami", user.AccessToken, null), Cancel), HttpStatusCode.Unauthorized, "auth.session_ended");

        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);
        for (var i = 0; i < 4; i++)
        {
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }

        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users WHERE core.typeid('prj', project_id) = $1", Cancel, project));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions WHERE core.typeid('prj', project_id) = $1", Cancel, project));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions WHERE core.typeid('prj', project_id) = $1", Cancel, other));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(WithUser(HttpMethod.Get, "/v1/auth/session", kept.AccessToken, other), Cancel)).StatusCode);
    }
}
