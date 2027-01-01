using System.Net;
using Npgsql;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.OAuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>Races between OAuth sign ins, and with the other sign in methods, end consistently (spec 0022, AC-6, AC-12).</summary>
public sealed class OAuthRaceTests(PostgresFixture postgres, OidcStubFixture oidc) : IClassFixture<PostgresFixture>, IClassFixture<OidcStubFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task One_code_sent_twice_at_once_gives_one_201_and_one_400()
    {
        var (host, owner, project, stub) = await StartAsync();
        await using var _h = host;
        using var setup = host.Client();
        var pkce = Pkce.New();
        var code = await setup.AuthorizeAsync(stub, project, "google", pkce, Cancel);

        var statuses = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            using var client = host.Client();
            using var response = await client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), Cancel);
            return response.StatusCode;
        }));

        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.BadRequest], statuses.Order());
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_sessions", Cancel));
    }

    [Fact]
    public async Task A_doubled_callback_never_undoes_the_first_one_while_it_exchanges_its_code()
    {
        var (host, owner, project, stub) = await StartAsync();
        await using var _h = host;
        using var setup = host.Client();
        var callback = stub.Approve(await setup.StartOAuthAsync(project, "google", Pkce.New(), Cancel));
        var hold = new TaskCompletionSource();
        stub.TokenHold = hold.Task;
        var before = stub.TokenRequests;

        using var firstClient = host.Client();
        var first = firstClient.CallbackAsync(callback, Cancel);
        while (stub.TokenRequests == before)
        {
            await Task.Delay(10, Cancel);
        }

        // The provider has used the code up and still holds its answer. The second callback gets the time to do harm.
        using var secondClient = host.Client();
        var second = secondClient.CallbackAsync(callback, Cancel);
        await Task.WhenAny(second, Task.Delay(500, Cancel));
        hold.SetResult();

        using var firstAnswer = await first;
        using var secondAnswer = await second;
        Assert.True(RedirectQuery(firstAnswer).ContainsKey("orvano_token"));
        await ApiTestHost.ProblemAsync(secondAnswer, HttpStatusCode.BadRequest, "auth.oauth_state_invalid");
        Assert.Equal(1, stub.TokenRequests - before);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.oauth_flows WHERE code_hash IS NOT NULL", Cancel));
    }

    [Fact]
    public async Task Two_first_sign_ins_for_one_account_at_once_make_one_user_and_one_identity()
    {
        var (host, owner, project, stub) = await StartAsync();
        await using var _h = host;
        using var setup = host.Client();
        var codes = new List<(string Code, Pkce Pkce)>();
        for (var i = 0; i < 2; i++)
        {
            var pkce = Pkce.New();
            codes.Add((await setup.AuthorizeAsync(stub, project, "google", pkce, Cancel), pkce));
        }

        var users = await Task.WhenAll(codes.Select(async c =>
        {
            using var client = host.Client();
            for (var attempt = 0; ; attempt++)
            {
                using var response = await client.SendAsync(OAuthSignIn(project, c.Code, c.Pkce.Verifier), Cancel);
                if (response.StatusCode == HttpStatusCode.ServiceUnavailable && attempt < 3)
                {
                    continue;
                }

                return UserOf(await JsonAsync(response, HttpStatusCode.Created, Cancel)).UserId;
            }
        }));

        Assert.Equal(users[0], users[1]);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.user_identities", Cancel));
    }

    [Fact]
    public async Task An_oauth_sign_in_beside_a_password_sign_up_for_one_email_ends_with_one_user()
    {
        var (host, owner, project, stub) = await StartAsync();
        await using var _h = host;
        using var setup = host.Client();
        var pkce = Pkce.New();
        var code = await setup.AuthorizeAsync(stub, project, "google", pkce, Cancel);

        var results = await Task.WhenAll(
            Task.Run(async () =>
            {
                using var client = host.Client();
                for (var attempt = 0; ; attempt++)
                {
                    using var response = await client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), Cancel);
                    if (response.StatusCode != HttpStatusCode.ServiceUnavailable || attempt >= 3)
                    {
                        return response.StatusCode;
                    }
                }
            }, Cancel),
            Task.Run(async () =>
            {
                using var client = host.Client();
                using var response = await client.SendAsync(Anonymous(HttpMethod.Post, "/v1/auth/password/sign_up", project, new { email = stub.Account.Email, password = UserPassword }), Cancel);
                return response.StatusCode;
            }, Cancel));

        Assert.Equal(HttpStatusCode.Created, results[0]);
        Assert.Contains(results[1], new[] { HttpStatusCode.Created, HttpStatusCode.Conflict });
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users WHERE email_verified_at IS NOT NULL AND password_hash IS NULL", Cancel));
    }

    [Fact]
    public async Task BusyRetrySignsInTheUserItFinds()
    {
        var (host, owner, project, stub) = await StartAsync();
        await using var _h = host;
        using var setup = host.Client();
        var pkce = Pkce.New();
        var code = await setup.AuthorizeAsync(stub, project, "google", pkce, Cancel);
        var projectId = Wire.Ids.ProjectId.Parse(project, null).Value;

        // Hold the project row so the sign in waits after choosing a new user, then add a user with the email under it.
        await using var connection = new NpgsqlConnection(owner);
        await connection.OpenAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        await using (var hold = new NpgsqlCommand("SELECT 1 FROM projects.projects WHERE id = $1 FOR UPDATE", connection, transaction))
        {
            hold.Parameters.AddWithValue(projectId);
            await hold.ExecuteNonQueryAsync(Cancel);
        }

        using var client = host.Client();
        var signIn = client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), Cancel);
        await WaitForLockWaitAsync(postgres.SuperuserFor(owner));
        await using (var wall = new NpgsqlCommand("SELECT set_config('orvano.project_id', $1, true)", connection, transaction))
        {
            wall.Parameters.AddWithValue(projectId.ToString());
            await wall.ExecuteNonQueryAsync(Cancel);
        }

        var userId = Guid.CreateVersion7();
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO auth.users (id, project_id, email, email_normalized, created_at, updated_at) VALUES ($1, $2, $3, $3, now(), now())", connection, transaction))
        {
            insert.Parameters.AddWithValue(userId);
            insert.Parameters.AddWithValue(projectId);
            insert.Parameters.AddWithValue(stub.Account.Email!);
            await insert.ExecuteNonQueryAsync(Cancel);
        }

        await transaction.CommitAsync(Cancel);
        using var busy = await signIn;
        await ApiTestHost.ProblemAsync(busy, HttpStatusCode.ServiceUnavailable, "auth.busy");
        Assert.Equal("1", busy.Headers.RetryAfter?.ToString());

        var tokens = await JsonAsync(await client.SendAsync(OAuthSignIn(project, code, pkce.Verifier), Cancel), HttpStatusCode.Created, Cancel);

        Assert.Equal(Wire.Ids.UserId.From(userId).ToString(), UserOf(tokens).UserId);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM auth.users", Cancel));
    }

    // Only a superuser sees the wait events of another login's sessions.
    private static async Task WaitForLockWaitAsync(string superuser)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await ScalarAsync<long>(superuser, "SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND datname = current_database()", Cancel) > 0)
            {
                return;
            }

            await Task.Delay(25, Cancel);
        }

        throw new TimeoutException("The sign in never waited on the project row.");
    }

    private async Task<(OrvanoAppFactory Host, string Owner, string Project, OidcStub.OidcStub Stub)> StartAsync()
    {
        var stub = oidc.Reset();
        var (host, owner, admin) = await StartWithOAuthAsync(postgres, stub, Cancel);
        using var client = host.Client();
        var (project, _) = await client.OAuthProjectAsync(admin, Cancel);
        await client.SaveProvidersAsync(stub, admin, project, Cancel);
        return (host, owner, project, stub);
    }
}
