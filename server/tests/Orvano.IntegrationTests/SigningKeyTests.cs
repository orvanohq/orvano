using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Secrets;
using Orvano.Modules.Auth.SigningKeys;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Each project's signing key, made and removed by the Auth module from the project events (spec 0012, AC-6, AC-7).</summary>
public sealed class SigningKeyTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_new_project_gets_one_es256_key_whose_private_half_opens_and_matches_its_jwk()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await ArmAsync(host);
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        await RunAsync(host);

        var rows = await KeysAsync(owner, project);
        var (id, algorithm, jwkText, privateKey) = Assert.Single(rows);
        Assert.Equal("ES256", algorithm);
        using var jwk = JsonDocument.Parse(jwkText);
        Assert.Equal("EC", jwk.RootElement.GetProperty("kty").GetString());
        Assert.Equal("P-256", jwk.RootElement.GetProperty("crv").GetString());
        Assert.Equal(id, jwk.RootElement.GetProperty("kid").GetString());
        Assert.StartsWith("sgk_", id, StringComparison.Ordinal);

        var pkcs8 = await host.UnprotectAsync(SecretScope.ForProject(ProjectId.Parse(project, null)), privateKey, context: id, purpose: SigningKeyJobs.Purpose);
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(pkcs8), out _);
        var q = key.ExportParameters(false).Q;
        Assert.Equal(jwk.RootElement.GetProperty("x").GetString(), Base64Url.EncodeToString(q.X));
        Assert.Equal(jwk.RootElement.GetProperty("y").GetString(), Base64Url.EncodeToString(q.Y));

        Assert.Equal([id], await ColumnAsync(owner, "SELECT payload->>'signing_key_id' FROM core.outbox_events WHERE type = 'signing_key.created'", Cancel));
        Assert.Equal([$"ES256:{id}"], await ColumnAsync(owner, "SELECT (diff->'after'->>'algorithm') || ':' || (diff->'after'->>'kid') FROM core.audit_events WHERE action = 'signing_key.created'", Cancel));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.data_keys WHERE core.typeid('prj', project_id) = $1", Cancel, project));

        // The private key appears in no log line, event or audit row.
        Assert.DoesNotContain(host.Logs.Entries, e => e.Message.Contains(pkcs8, StringComparison.Ordinal) || (e.Exception?.ToString().Contains(pkcs8, StringComparison.Ordinal) ?? false));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE payload::text LIKE '%' || $1 || '%'", Cancel, pkcs8[..40]));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.audit_events WHERE coalesce(diff::text, '') LIKE '%' || $1 || '%'", Cancel, pkcs8[..40]));
        Assert.Contains(host.Logs.Entries, e => e.Message.Contains($"Created the signing key {id}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_private_key_copied_under_another_key_id_does_not_open()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await ArmAsync(host);
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await RunAsync(host);
        var (_, _, _, privateKey) = Assert.Single(await KeysAsync(owner, project));

        // The protection context is the key's own ID, so the same bytes under any other ID fail authentication.
        var scope = SecretScope.ForProject(ProjectId.Parse(project, null));
        var other = SigningKeyId.New().ToString();
        var exception = await Assert.ThrowsAsync<SecretProtectionException>(() => host.UnprotectAsync(scope, privateKey, context: other, purpose: SigningKeyJobs.Purpose));
        Assert.Equal(SecretFailure.AuthenticationFailed, exception.Reason);
    }

    [Fact]
    public async Task The_event_twice_and_the_job_twice_still_leave_one_key()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await ArmAsync(host);
        var body = await client.CreateProjectAsync(admin, "Store", Cancel);
        var project = ProjectId.Parse(body.GetProperty("id").GetString()!, null);
        var organization = OrganizationId.Parse(body.GetProperty("organization_id").GetString()!, null);

        await RunAsync(host);
        await host.EnqueueJobAsync(SigningKeyJobs.Create, new ProjectRef(project, organization), Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);
        await ExecuteAsync(owner, "UPDATE core.event_cursors SET position = 0 WHERE consumer = 'auth_projects'", Cancel);
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Single(await KeysAsync(owner, project.ToString()));
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'signing_key.created'", Cancel));
    }

    [Fact]
    public async Task A_project_found_with_no_key_at_startup_gets_one()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await ArmAsync(host);
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        // The created event was never delivered: only the startup repair can find the project.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SigningKeyRepair>().RunAsync(Cancel);
        }

        await host.Jobs().RunJobsOnceAsync(Cancel);
        await host.Jobs().RunJobsOnceAsync(Cancel);

        Assert.Single(await KeysAsync(owner, project));
    }

    [Fact]
    public async Task A_deleted_project_loses_its_key_and_writes_signing_key_deleted()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await ArmAsync(host);
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        await RunAsync(host);
        var (id, _, _, _) = Assert.Single(await KeysAsync(owner, project));

        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);
        await RunAsync(host);

        Assert.Empty(await KeysAsync(owner, project));
        Assert.Equal([id], await ColumnAsync(owner, "SELECT payload->>'signing_key_id' FROM core.outbox_events WHERE type = 'signing_key.deleted'", Cancel));
        Assert.Equal([$"ES256:{id}"], await ColumnAsync(owner, "SELECT (diff->'before'->>'algorithm') || ':' || (diff->'before'->>'kid') FROM core.audit_events WHERE action = 'signing_key.deleted'", Cancel));
    }

    [Fact]
    public async Task A_key_job_that_runs_after_its_project_is_gone_makes_no_key_and_no_data_key()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        await ArmAsync(host);
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);
        Assert.Equal(HttpStatusCode.NoContent, (await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel)).StatusCode);

        // Both events reach the consumer now; the create job runs for a project that is already gone.
        await RunAsync(host);

        Assert.Empty(await KeysAsync(owner, project));
        Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.data_keys WHERE core.typeid('prj', project_id) = $1", Cancel, project));
    }

    [Fact]
    public async Task A_delete_sent_while_a_job_holds_the_project_waits_then_is_busy()
    {
        var (host, owner, admin) = await StartAsync(postgres, Cancel, new Dictionary<string, string> { ["Projects:DeleteLockTimeout"] = "00:00:01" });
        await using var _h = host;
        using var client = host.Client();
        await ArmAsync(host);
        var project = await client.CreateProjectIdAsync(admin, "Store", Cancel);

        await using var connection = await host.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        Assert.True(await host.Services.GetRequiredService<IProjectDirectory>().HoldAsync(connection, transaction, ProjectId.Parse(project, null), Cancel));

        await ApiTestHost.ProblemAsync(await client.SendAsync(Request(HttpMethod.Delete, $"/v1/projects/{project}", admin), Cancel), HttpStatusCode.Conflict, "project.busy");
        await transaction.RollbackAsync(Cancel);
        Assert.Equal(1L, await ScalarAsync<long>(owner, "SELECT count(*) FROM projects.projects", Cancel));
    }

    // A new consumer's bookmark starts at the log's end on its first round (spec 0008), so it runs once before the test's events.
    private static async Task ArmAsync(OrvanoAppFactory host) => await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);

    private static async Task RunAsync(OrvanoAppFactory host)
    {
        await host.Relay().RelayOnceAsync(Cancel);
        await host.Consumers().RunConsumerOnceAsync("auth_projects", Cancel);

        // The startup repair job may be ahead of ours in the queue.
        for (var i = 0; i < 3; i++)
        {
            await host.Jobs().RunJobsOnceAsync(Cancel);
        }
    }

    private static async Task<List<(string Id, string Algorithm, string Jwk, byte[] PrivateKey)>> KeysAsync(string owner, string project)
    {
        var rows = new List<(string, string, string, byte[])>();
        await using var connection = new NpgsqlConnection(owner);
        await connection.OpenAsync(Cancel);
        await using var command = new NpgsqlCommand("SELECT core.typeid('sgk', id), algorithm, public_jwk::text, private_key FROM auth.signing_keys WHERE core.typeid('prj', project_id) = $1", connection);
        command.Parameters.AddWithValue(project);
        await using var reader = await command.ExecuteReaderAsync(Cancel);
        while (await reader.ReadAsync(Cancel))
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), (byte[])reader[3]));
        }

        return rows;
    }
}
