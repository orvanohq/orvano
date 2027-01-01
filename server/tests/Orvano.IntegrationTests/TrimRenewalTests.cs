using Npgsql;
using Orvano.Infrastructure.Pipeline;
using Orvano.Modules.Auth.Sessions;
using Orvano.Modules.Auth.UserSessions;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>A row that is renewed while a trim waits for it stays: the trim checks again what it deletes (specs 0016, 0018, 0021, 0022 and 0024).</summary>
public sealed class TrimRenewalTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Hash = "sha256('x'::bytea)";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // $1 is the project, $2 the admin account.
    [Theory]
    [InlineData("account_password_resets",
        $"INSERT INTO auth.account_password_resets (account_id, token_hash, email_id, created_at, expires_at) SELECT $2, {Hash}, gen_random_uuid(), now() - interval '2 hours', now() - interval '1 hour' WHERE $1 IS NOT NULL",
        "expires_at = now() + interval '1 hour'")]
    [InlineData("user_sessions",
        $"WITH u AS (INSERT INTO auth.users (id, project_id, created_at, updated_at) SELECT gen_random_uuid(), $1, now(), now() WHERE $2 IS NOT NULL RETURNING id) INSERT INTO auth.user_sessions (id, project_id, user_id, refresh_token_hash, sign_in_method, created_at, last_refreshed_at, expires_at) SELECT gen_random_uuid(), $1, id, {Hash}, 'password', now() - interval '60 days', now() - interval '40 days', now() + interval '60 days' FROM u",
        "last_refreshed_at = now()")]
    [InlineData("user_sign_in_failures",
        "INSERT INTO auth.user_sign_in_failures (project_id, email_key, failures, window_started_at) SELECT $1, 'ada@example.com', 3, now() - interval '9 days' WHERE $2 IS NOT NULL",
        "failures = 1, window_started_at = now()")]
    [InlineData("sign_in_tokens",
        $"INSERT INTO auth.sign_in_tokens (project_id, email_normalized, kind, email, token_hash, create_user, created_at, expires_at) SELECT $1, 'ada@example.com', 'passcode', 'ada@example.com', {Hash}, true, now() - interval '2 hours', now() - interval '1 hour' WHERE $2 IS NOT NULL",
        "expires_at = now() + interval '1 hour'")]
    [InlineData("oauth_flows",
        $"INSERT INTO auth.oauth_flows (state_hash, project_id, provider, redirect_url, code_challenge, callback_url, create_user, created_at, expires_at) SELECT {Hash}, $1, 'google', 'https://app.example.com/', 'c', 'https://api.example.com/', true, now() - interval '2 hours', now() - interval '1 hour' WHERE $2 IS NOT NULL",
        "expires_at = now() + interval '1 hour'")]
    public async Task A_row_renewed_while_the_trim_waits_for_it_stays(string table, string insert, string renewal)
    {
        var owner = await postgres.CreateDatabaseAsync();
        await using var host = await PipelineTestHost.Create(owner, settings: Settings(), clock: new ManualClock(DateTimeOffset.UtcNow), consumers: false).StartAsync(Cancel);
        var admin = await host.ClaimAsAdminAsync(Cancel);
        using var client = host.Client();
        var (project, _) = await client.ProjectWithKeyAsync(admin, Cancel);
        var account = await ScalarAsync<Guid>(owner, "SELECT id FROM auth.accounts", Cancel);
        await ExecuteAsync(owner, insert, Cancel, ProjectId.Parse(project, null).Value, account);

        await using var renewing = new NpgsqlConnection(owner);
        await renewing.OpenAsync(Cancel);
        await using var transaction = await renewing.BeginTransactionAsync(Cancel);
        await using (var renew = new NpgsqlCommand($"UPDATE auth.{table} SET {renewal}", renewing, transaction))
        {
            Assert.Equal(1, await renew.ExecuteNonQueryAsync(Cancel));
        }

        await host.EnqueueJobAsync(table == "account_password_resets" ? AuthJobs.TrimSessions : UserSessionJobs.TrimUserSessions, NoPayload.Value, Cancel);
        var trim = Task.Run(() => host.Jobs().RunJobsOnceAsync(Cancel), Cancel);
        await WaitForLockAsync(postgres.SuperuserFor(owner), $"DELETE FROM auth.{table}", trim);
        await transaction.CommitAsync(Cancel);
        await trim;

        Assert.Equal(1L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM auth.{table}", Cancel));
    }

    // Only a superuser sees the wait events of another login's sessions.
    private static async Task WaitForLockAsync(string superuser, string query, Task waiting)
    {
        for (var i = 0; i < 400; i++)
        {
            if (await ScalarAsync<long>(superuser, "SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND datname = current_database() AND query LIKE '%' || $1 || '%'", Cancel, query) > 0)
            {
                return;
            }

            Assert.False(waiting.IsFaulted, waiting.Exception?.ToString());
            await Task.Delay(25, Cancel);
        }

        throw new TimeoutException("The trim never waited for the row.");
    }
}
