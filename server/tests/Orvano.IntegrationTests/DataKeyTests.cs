using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Api.DryRun;
using Orvano.Infrastructure.Secrets;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.ApiTestHost;
using static Orvano.IntegrationTests.SecretsTestHelpers;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>Data keys: made on first use, kept through a dry run's throwaway, and deleted (spec 0009, AC-3, AC-4, AC-8).</summary>
public sealed class DataKeyTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string Value = "smtp-password-123";

    private OrvanoAppFactory _host = null!;
    private string _superuser = "";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        var owner = await postgres.CreateDatabaseAsync();
        _superuser = postgres.SuperuserFor(owner);

        // The cache is on (5 minutes), as in production: the delete tests prove it never serves a deleted key.
        _host = await Create(owner, Keys(OrvanoAppFactory.NewMasterKey(), cache: true)).StartAsync(Cancel);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private Task<long> RowsAsync(ProjectId project) =>
        ScalarAsync<long>(_superuser, "SELECT count(*) FROM core.data_keys WHERE project_id = $1", Cancel, project.Value)!;

    private Task<long> AuditAsync(string action, ProjectId? project) =>
        ScalarAsync<long>(_superuser, "SELECT count(*) FROM core.audit_events WHERE action = $1 AND project_id IS NOT DISTINCT FROM $2", Cancel, action, (object?)project?.Value ?? DBNull.Value)!;

    // ---- AC-3 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_first_protect_makes_one_row_and_one_audit_row_as_the_system_and_a_later_one_adds_none()
    {
        var project = ProjectId.New();

        await _host.ProtectAsync(SecretScope.ForProject(project), Value);
        await _host.ProtectAsync(SecretScope.ForProject(project), Value);

        Assert.Equal(1L, await RowsAsync(project));
        Assert.Equal(1L, await AuditAsync("data_key.created", project));
        var id = await ScalarAsync<Guid>(_superuser, "SELECT id FROM core.data_keys WHERE project_id = $1", Cancel, project.Value);
        using var audit = await AuditRowAsync("data_key.created", id);
        Assert.Equal("system", audit.RootElement.GetProperty("actor_type").GetString());
        Assert.Equal("data_key", audit.RootElement.GetProperty("target_type").GetString());
        var diff = audit.RootElement.GetProperty("diff");
        Assert.Equal(JsonValueKind.Null, diff.GetProperty("before").ValueKind);
        Assert.Equal("project", diff.GetProperty("after").GetProperty("scope").GetString());
        Assert.Equal(_host.Services.GetRequiredService<MasterKeyring>().CurrentId, diff.GetProperty("after").GetProperty("master_key_id").GetString());
    }

    // covers: AC-3 (value sourcing "Protect, one clock read"): the key row and its audit row share one time.
    [Fact]
    public async Task A_new_keys_created_at_equals_its_audit_rows_occurred_at()
    {
        var project = ProjectId.New();

        await _host.ProtectAsync(SecretScope.ForProject(project), Value);

        Assert.Equal(1L, await ScalarAsync<long>(_superuser, """
            SELECT count(*) FROM core.data_keys d
            JOIN core.audit_events a ON a.action = 'data_key.created' AND a.target_id = d.id::text
            WHERE d.project_id = $1 AND a.occurred_at = d.created_at
            """, Cancel, project.Value));
    }

    // covers: AC-1 (value sourcing "Protect, the data key and its ID" and "each nonce"): bytes 1 to 16 name the row, bytes 17 to 28 are fresh.
    [Fact]
    public async Task Every_value_names_its_data_key_row_and_carries_a_fresh_nonce()
    {
        var project = ProjectId.New();
        var scope = SecretScope.ForProject(project);

        var first = await _host.ProtectAsync(scope, Value);
        var second = await _host.ProtectAsync(scope, Value);

        var id = await ScalarAsync<Guid>(_superuser, "SELECT id FROM core.data_keys WHERE project_id = $1", Cancel, project.Value);
        Assert.Equal(id, new Guid(first.AsSpan(1, 16), bigEndian: true));
        Assert.Equal(id, new Guid(second.AsSpan(1, 16), bigEndian: true));
        Assert.NotEqual(first[17..29], second[17..29]);
    }

    // A cache miss on the protect path looks the key up by scope; that must stay an index lookup as projects grow.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_lookup_by_scope_uses_the_project_index(bool project)
    {
        await _host.ProtectAsync(SecretScope.ForProject(ProjectId.New()), Value);
        await _host.ProtectAsync(SecretScope.Instance, Value);
        await using var connection = new NpgsqlConnection(_superuser);
        await connection.OpenAsync(Cancel);
        await using (var off = new NpgsqlCommand("SET enable_seqscan = off", connection))
        {
            await off.ExecuteNonQueryAsync(Cancel);
        }

        await using var explain = new NpgsqlCommand("EXPLAIN " + (project ? DataKeyStore.ByProject : DataKeyStore.ByInstance), connection);
        if (project)
        {
            explain.Parameters.Add(DataKeyStore.Uuid(Guid.CreateVersion7()));
        }

        var plan = new List<string>();
        await using (var reader = await explain.ExecuteReaderAsync(Cancel))
        {
            while (await reader.ReadAsync(Cancel))
            {
                plan.Add(reader.GetString(0));
            }
        }

        Assert.Contains("ux_data_keys_project_id", string.Join('\n', plan), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_instance_key_is_one_row_with_no_project()
    {
        await _host.ProtectAsync(SecretScope.Instance, Value);
        await _host.ProtectAsync(SecretScope.Instance, Value);

        Assert.Equal(1L, await ScalarAsync<long>(_superuser, "SELECT count(*) FROM core.data_keys WHERE project_id IS NULL", Cancel));
        Assert.Equal(1L, await AuditAsync("data_key.created", null));
    }

    [Fact]
    public async Task Twenty_concurrent_first_calls_make_one_row_and_one_audit_row_and_every_value_opens()
    {
        var project = ProjectId.New();
        var scope = SecretScope.ForProject(project);

        var values = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => _host.ProtectAsync(scope, $"value-{i}"), Cancel)));

        Assert.Equal(1L, await RowsAsync(project));
        Assert.Equal(1L, await AuditAsync("data_key.created", project));
        for (var i = 0; i < values.Length; i++)
        {
            Assert.Equal($"value-{i}", await _host.UnprotectAsync(scope, values[i]));
        }
    }

    [Fact]
    public async Task The_key_stays_when_the_callers_transaction_rolls_back()
    {
        var project = ProjectId.New();
        await using var scope = _host.Services.CreateAsyncScope();
        await using var connection = await scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);

        var bytes = await scope.ServiceProvider.GetRequiredService<ISecretProtector>().ProtectAsync(SecretScope.ForProject(project), SecretProbes.Purpose, new SecretValue(Value), "ctx", Cancel);
        await transaction.RollbackAsync(Cancel);

        Assert.Equal(1L, await RowsAsync(project));
        Assert.Equal(Value, await _host.UnprotectAsync(SecretScope.ForProject(project), bytes));
    }

    [Fact]
    public async Task Unprotect_of_an_unknown_key_makes_no_row()
    {
        var project = ProjectId.New();
        var forged = new byte[46];
        forged[0] = 0x01;
        Guid.CreateVersion7().TryWriteBytes(forged.AsSpan(1, 16), bigEndian: true, out _);

        Assert.Equal(SecretFailure.KeyNotFound, await FailureAsync(() => _host.UnprotectAsync(SecretScope.ForProject(project), forged)));
        Assert.Equal(0L, await RowsAsync(project));
    }

    [Fact]
    public async Task A_key_made_by_a_request_records_its_actor()
    {
        var project = ProjectId.New();
        var actor = NewAccount();
        using var client = _host.CreateClient();

        using var response = await client.SendAsync(Request(HttpMethod.Post, $"/v1/test/projects/{project}/secrets", new { name = "smtp", value = Value }, actor), Cancel);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var id = await ScalarAsync<Guid>(_superuser, "SELECT id FROM core.data_keys WHERE project_id = $1", Cancel, project.Value);
        using var audit = await AuditRowAsync("data_key.created", id);
        Assert.Equal("account", audit.RootElement.GetProperty("actor_type").GetString());
        Assert.Equal(actor.Id, audit.RootElement.GetProperty("actor_id").GetGuid());
        Assert.False(string.IsNullOrEmpty(audit.RootElement.GetProperty("request_id").GetString()));
    }

    [Fact]
    public async Task Making_a_key_never_marks_the_requests_idempotency_key_committed()
    {
        var project = ProjectId.New();
        using var client = _host.CreateClient();
        using var request = Request(HttpMethod.Post, $"/v1/test/projects/{project}/secrets/fail", new { name = "smtp", value = Value }, NewAccount());
        request.Headers.Add("Idempotency-Key", "secrets-fail-1");

        using var response = await client.SendAsync(request, Cancel);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(1L, await RowsAsync(project));
        Assert.Equal(0L, await ScalarAsync<long>(_superuser, "SELECT count(*) FROM core.idempotency_keys WHERE key = 'secrets-fail-1' AND state <> 'started'", Cancel));
    }

    // ---- AC-4 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_dry_run_writes_no_key_and_no_audit_row_and_still_reads_its_value_back()
    {
        var project = ProjectId.New();
        using var client = _host.CreateClient();
        using var request = Request(HttpMethod.Post, $"/v1/test/projects/{project}/secrets", new { name = "smtp", value = Value }, NewAccount());
        request.Headers.Add("Orvano-Dry-Run", "true");

        using var response = await client.SendAsync(request, Cancel);

        var text = await response.Content.ReadAsStringAsync(Cancel);
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        using var json = JsonDocument.Parse(text);
        Assert.Equal(201, json.RootElement.GetProperty("status").GetInt32());
        Assert.Equal(SecretFormat.Utf8.GetByteCount(Value) + 45, json.RootElement.GetProperty("result").GetProperty("protected_length").GetInt32());
        Assert.Equal(0L, await RowsAsync(project));
        Assert.Equal(0L, await AuditAsync("data_key.created", project));
    }

    [Fact]
    public async Task A_dry_run_throwaway_key_is_zeroed_when_its_scope_ends()
    {
        var project = SecretScope.ForProject(ProjectId.New());
        byte[] key;
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<DryRunContext>().Activate();
            var protector = scope.ServiceProvider.GetRequiredService<SecretProtector>();
            var bytes = await protector.ProtectAsync(project, SecretProbes.Purpose, new SecretValue(Value), null, Cancel);
            key = protector.ThrowawayKeys.Single();
            Assert.Contains(key, b => b != 0);
            Assert.Equal(Value, (await protector.UnprotectAsync(project, SecretProbes.Purpose, bytes, null, Cancel)).Reveal());
        }

        Assert.All(key, b => Assert.Equal(0, b));
        Assert.Equal(0L, await RowsAsync(project.ProjectId!.Value));
    }

    // ---- AC-8 ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_committed_delete_makes_the_projects_values_fail_at_once_and_leaves_other_projects_alone()
    {
        var project = ProjectId.New();
        var other = ProjectId.New();
        var bytes = await _host.ProtectAsync(SecretScope.ForProject(project), Value);
        var otherBytes = await _host.ProtectAsync(SecretScope.ForProject(other), Value);
        Assert.Equal(Value, await _host.UnprotectAsync(SecretScope.ForProject(project), bytes));

        Assert.True(await DeleteAsync(project, commit: true));

        Assert.Equal(SecretFailure.KeyNotFound, await FailureAsync(() => _host.UnprotectAsync(SecretScope.ForProject(project), bytes)));
        Assert.Equal(Value, await _host.UnprotectAsync(SecretScope.ForProject(other), otherBytes));
        Assert.Equal(0L, await RowsAsync(project));
        Assert.Equal(1L, await AuditAsync("data_key.deleted", project));
    }

    [Fact]
    public async Task A_load_that_read_the_row_while_the_delete_was_open_does_not_bring_the_key_back()
    {
        var project = ProjectId.New();
        var scope = SecretScope.ForProject(project);
        var bytes = await _host.ProtectAsync(scope, Value);

        await using var services = _host.Services.CreateAsyncScope();
        services.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(TestActor);
        await using var connection = await services.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        Assert.True(await services.ServiceProvider.GetRequiredService<ISecretKeys>().DeleteProjectKeyAsync(connection, transaction, project, DateTimeOffset.UtcNow, Cancel));

        // The delete is not committed: this load still reads the row and opens the value, but may not cache the key.
        Assert.Equal(Value, await _host.UnprotectAsync(scope, bytes));
        await transaction.CommitAsync(Cancel);

        Assert.Equal(SecretFailure.KeyNotFound, await FailureAsync(() => _host.UnprotectAsync(scope, bytes)));
    }

    [Fact]
    public async Task A_rolled_back_delete_changes_nothing()
    {
        var project = ProjectId.New();
        var bytes = await _host.ProtectAsync(SecretScope.ForProject(project), Value);

        Assert.True(await DeleteAsync(project, commit: false));

        Assert.Equal(1L, await RowsAsync(project));
        Assert.Equal(0L, await AuditAsync("data_key.deleted", project));
        Assert.Equal(Value, await _host.UnprotectAsync(SecretScope.ForProject(project), bytes));
    }

    // covers: AC-8 (value sourcing "Delete, occurred_at"): the audit row carries the caller's time, not a fresh clock read.
    [Fact]
    public async Task A_delete_writes_its_audit_row_at_the_time_the_caller_gives()
    {
        var project = ProjectId.New();
        await _host.ProtectAsync(SecretScope.ForProject(project), Value);
        var occurredAt = new DateTimeOffset(2026, 3, 14, 15, 9, 26, TimeSpan.Zero);

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(TestActor);
            await using var connection = await scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
            await using var transaction = await connection.BeginTransactionAsync(Cancel);
            Assert.True(await scope.ServiceProvider.GetRequiredService<ISecretKeys>().DeleteProjectKeyAsync(connection, transaction, project, occurredAt, Cancel));
            await transaction.CommitAsync(Cancel);
        }

        Assert.Equal(occurredAt.UtcDateTime, await ScalarAsync<DateTime>(_superuser,
            "SELECT occurred_at FROM core.audit_events WHERE action = 'data_key.deleted' AND project_id = $1", Cancel, project.Value));
    }

    [Fact]
    public async Task Deleting_a_project_with_no_key_returns_false_and_writes_nothing()
    {
        var project = ProjectId.New();

        Assert.False(await DeleteAsync(project, commit: true));
        Assert.Equal(0L, await AuditAsync("data_key.deleted", project));
    }

    [Fact]
    public async Task A_dry_run_delete_keeps_the_row_and_postgres_refuses_a_raw_commit()
    {
        var project = ProjectId.New();
        var bytes = await _host.ProtectAsync(SecretScope.ForProject(project), Value);

        await using (var scope = _host.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(TestActor);
            scope.ServiceProvider.GetRequiredService<DryRunContext>().Activate();
            await using var connection = await scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
            await using var transaction = await connection.BeginTransactionAsync(Cancel);
            Assert.True(await scope.ServiceProvider.GetRequiredService<ISecretKeys>().DeleteProjectKeyAsync(connection, transaction, project, DateTimeOffset.UtcNow, Cancel));

            await AssertPostgresErrorAsync("OR002", () => transaction.CommitAsync(Cancel));
        }

        Assert.Equal(1L, await RowsAsync(project));
        Assert.Equal(Value, await _host.UnprotectAsync(SecretScope.ForProject(project), bytes));
    }

    [Fact]
    public async Task Delete_needs_the_callers_open_transaction()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        await using var connection = await scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);

        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<ISecretKeys>().DeleteProjectKeyAsync(connection, null!, ProjectId.New(), DateTimeOffset.UtcNow, Cancel));
    }

    private async Task<bool> DeleteAsync(ProjectId project, bool commit)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(TestActor);
        await using var connection = await scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        var deleted = await scope.ServiceProvider.GetRequiredService<ISecretKeys>().DeleteProjectKeyAsync(connection, transaction, project, DateTimeOffset.UtcNow, Cancel);
        if (commit)
        {
            await transaction.CommitAsync(Cancel);
        }
        else
        {
            await transaction.RollbackAsync(Cancel);
        }

        return deleted;
    }

    private async Task<JsonDocument> AuditRowAsync(string action, Guid dataKeyId)
    {
        var json = await ScalarAsync<string>(_superuser,
            "SELECT row_to_json(a)::text FROM core.audit_events a WHERE action = $1 AND target_id = $2", Cancel, action, dataKeyId.ToString("D"));
        return JsonDocument.Parse(json!);
    }
}
