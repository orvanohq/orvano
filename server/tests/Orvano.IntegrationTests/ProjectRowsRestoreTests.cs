using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Api;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.AuthTestSupport;
using static Orvano.IntegrationTests.DbTestSupport;
using static Orvano.IntegrationTests.ProjectTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;
using static Orvano.IntegrationTests.UserTestSupport;

namespace Orvano.IntegrationTests;

/// <summary>
/// The Database module's <see cref="IProjectRowsRestore"/> (spec 0092, AC-12 and AC-13) against real Postgres 17 and the
/// real <c>pg_dump</c> and <c>pg_restore</c> (through <c>tools/pgtools-docker</c>): the rows of a project's dump come back
/// exactly, its sequences continue after them, no row event is written and another project is untouched; a fingerprint
/// that no longer matches, a login that may not set <c>session_replication_role</c> and a load Postgres refuses change nothing.
/// </summary>
public sealed class ProjectRowsRestoreTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_restore_brings_back_the_dumped_rows_exactly_and_the_sequences_continue()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.CreateClient();
        var (project, key) = await client.RowsProjectAsync(admin, CreateTable("notes"), AddColumn("notes", "body", "text"));
        var other = await client.CreateProjectIdAsync(admin, "Other", Cancel);
        var (_, otherKey) = await client.CreateKeyAsync(admin, other, Cancel, [ApiScopes.DatabaseRead, ApiScopes.DatabaseWrite]);
        await client.MigrateAsync(admin, other, CreateTable("notes"), AddColumn("notes", "body", "text"));
        foreach (var body in new[] { "first", "second", "it's \"third\"\twith\nlines \\ and ü" })
        {
            await client.InsertAsync(key, project, "notes", new { body });
        }

        await client.InsertAsync(otherKey, other, "notes", new { body = "other project" });
        var id = ProjectId.Parse(project, null);
        var schema = ProjectSchema.SchemaName(id, DatabaseId.DefaultOf(id));
        await AsOwnerAsync(owner, id, $"CREATE SEQUENCE \"{schema}\".counter; SELECT nextval('\"{schema}\".counter'); SELECT nextval('\"{schema}\".counter'); SELECT nextval('\"{schema}\".counter')");

        var restore = host.Services.GetRequiredService<IProjectRowsRestore>();
        Assert.Equal(["default.notes"], await restore.TableNamesAsync(id, Cancel));
        var fingerprint = await host.Services.GetRequiredService<ISchemaFingerprint>().ComputeAsync(id, Cancel);
        var dumped = await RowsAsync(owner, schema);
        var otherRows = await RowsAsync(owner, ProjectSchema.SchemaName(ProjectId.Parse(other, null), DatabaseId.DefaultOf(ProjectId.Parse(other, null))));
        var dump = await DumpAsync(host, schema);

        // What changes after the dump: a row changed, a row deleted, a row added, the sequence moved on.
        await ExecuteAsync(owner, $"UPDATE \"{schema}\".notes SET body = 'changed' WHERE body = 'first'", Cancel);
        await ExecuteAsync(owner, $"DELETE FROM \"{schema}\".notes WHERE body = 'second'", Cancel);
        await client.InsertAsync(key, project, "notes", new { body = "later" });
        await ExecuteAsync(owner, $"SELECT nextval('\"{schema}\".counter') FROM generate_series(1, 5)", Cancel);
        var events = await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel);
        await GrantReplicationRoleAsync(owner);

        var restored = await restore.RestoreAsync(id, fingerprint, OrvanoAppFactory.TestPgToolsPath, Writer(dump), CommitAsync, Cancel);

        Assert.Equal(new ProjectRowsRestored(1, 3), restored);
        Assert.Equal(dumped, await RowsAsync(owner, schema));
        Assert.Equal(4L, await ScalarAsync<long>(owner, $"SELECT nextval('\"{schema}\".counter')", Cancel));
        Assert.Equal(otherRows, await RowsAsync(owner, ProjectSchema.SchemaName(ProjectId.Parse(other, null), DatabaseId.DefaultOf(ProjectId.Parse(other, null)))));
        Assert.Equal(events, await ScalarAsync<long>(owner, "SELECT count(*) FROM core.outbox_events", Cancel));

        // The API writes to the restored rows afterwards.
        await client.InsertAsync(key, project, "notes", new { body = "after" });
        Assert.Equal(4L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM \"{schema}\".notes", Cancel));
    }

    [Fact]
    public async Task A_fingerprint_that_no_longer_matches_changes_nothing()
    {
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.CreateClient();
        var (project, key) = await client.RowsProjectAsync(admin, CreateTable("notes"), AddColumn("notes", "body", "text"));
        await client.InsertAsync(key, project, "notes", new { body = "kept" });
        var id = ProjectId.Parse(project, null);
        var schema = ProjectSchema.SchemaName(id, DatabaseId.DefaultOf(id));
        var restore = host.Services.GetRequiredService<IProjectRowsRestore>();
        var fingerprint = await host.Services.GetRequiredService<ISchemaFingerprint>().ComputeAsync(id, Cancel);
        var dump = await DumpAsync(host, schema);
        await client.InsertAsync(key, project, "notes", new { body = "after the dump" });
        var before = await RowsAsync(owner, schema);

        // A wrong fingerprint.
        var refused = await Assert.ThrowsAsync<ProjectRowsRestoreException>(() =>
            restore.RestoreAsync(id, new string('0', 64), OrvanoAppFactory.TestPgToolsPath, Writer(dump), CommitAsync, Cancel));
        Assert.Equal("schema_changed", refused.Reason);
        Assert.Equal(before, await RowsAsync(owner, schema));

        // A table added since the dump.
        await client.MigrateAsync(admin, project, CreateTable("later"));
        refused = await Assert.ThrowsAsync<ProjectRowsRestoreException>(() =>
            restore.RestoreAsync(id, fingerprint, OrvanoAppFactory.TestPgToolsPath, Writer(dump), CommitAsync, Cancel));
        Assert.Equal("schema_changed", refused.Reason);
        Assert.Equal(before, await RowsAsync(owner, schema));
        Assert.Equal(["default.later", "default.notes"], await restore.TableNamesAsync(id, Cancel));
    }

    // covers: spec 0094, AC-21 (review finding: the fingerprint holds each database's ID, not only its name)
    [Fact]
    public async Task A_database_made_again_under_its_name_changes_the_fingerprint()
    {
        var (host, _, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.CreateClient();
        var (project, key) = await client.RowsProjectAsync(admin);
        var id = ProjectId.Parse(project, null);
        var fingerprints = host.Services.GetRequiredService<ISchemaFingerprint>();

        await MakeShopAsync(client, admin, project, key);
        var before = await fingerprints.ComputeAsync(id, Cancel);
        Assert.Equal(System.Net.HttpStatusCode.NoContent,
            (await client.SendAsync(WithUser(HttpMethod.Delete, "/v1/databases/shop?confirm=shop", key, project), Cancel)).StatusCode);
        await MakeShopAsync(client, admin, project, key);

        Assert.NotEqual(before, await fingerprints.ComputeAsync(id, Cancel));
    }

    private static async Task MakeShopAsync(HttpClient client, TestSession admin, string project, string key)
    {
        await JsonAsync(await client.SendAsync(WithUser(HttpMethod.Post, "/v1/databases", key, project, new { name = "shop" }), Cancel), System.Net.HttpStatusCode.Created, Cancel);
        var plan = await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, "/v1/db/shop/migrations", admin, project,
            new { operations = new[] { CreateTable("items") } }), Cancel), System.Net.HttpStatusCode.Created, Cancel);
        await JsonAsync(await client.SendAsync(InProject(HttpMethod.Post, $"/v1/db/shop/migrations/{plan.GetProperty("id").GetString()}/apply", admin, project, new { }), Cancel),
            System.Net.HttpStatusCode.OK, Cancel);
    }

    [Fact]
    public async Task A_load_Postgres_refuses_rolls_back_and_names_no_row_value()
    {
        const string Duplicate = "duplicate-value-5e1b";
        var (host, owner, admin) = await ProjectTestSupport.StartAsync(postgres, Cancel);
        await using var _ = host;
        using var client = host.CreateClient();
        var (project, key) = await client.RowsProjectAsync(admin, CreateTable("notes"), AddColumn("notes", "body", "text"));
        await client.InsertAsync(key, project, "notes", new { body = Duplicate });
        await client.InsertAsync(key, project, "notes", new { body = Duplicate });
        var id = ProjectId.Parse(project, null);
        var schema = ProjectSchema.SchemaName(id, DatabaseId.DefaultOf(id));
        var restore = host.Services.GetRequiredService<IProjectRowsRestore>();
        var fingerprint = await host.Services.GetRequiredService<ISchemaFingerprint>().ComputeAsync(id, Cancel);
        var dump = await DumpAsync(host, schema);

        // A unique index is not a constraint, so the fingerprint still matches; the load is the second check.
        await ExecuteAsync(owner, $"DELETE FROM \"{schema}\".notes WHERE ctid = (SELECT ctid FROM \"{schema}\".notes LIMIT 1)", Cancel);
        await AsOwnerAsync(owner, id, $"CREATE UNIQUE INDEX notes_body_unique ON \"{schema}\".notes (body)");
        await client.InsertAsync(key, project, "notes", new { body = "other" });
        var before = await RowsAsync(owner, schema);

        // A login that may not set session_replication_role fails before any change, naming the grant.
        var refused = await Assert.ThrowsAsync<ProjectRowsRestoreException>(() =>
            restore.RestoreAsync(id, fingerprint, OrvanoAppFactory.TestPgToolsPath, Writer(dump), CommitAsync, Cancel));
        Assert.Equal("privileges", refused.Reason);
        Assert.Contains("GRANT SET ON PARAMETER session_replication_role", refused.Message, StringComparison.Ordinal);
        Assert.Equal(before, await RowsAsync(owner, schema));

        await GrantReplicationRoleAsync(owner);
        refused = await Assert.ThrowsAsync<ProjectRowsRestoreException>(() =>
            restore.RestoreAsync(id, fingerprint, OrvanoAppFactory.TestPgToolsPath, Writer(dump), CommitAsync, Cancel));
        Assert.Equal("load_failed", refused.Reason);
        Assert.Contains("23505", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Duplicate, refused.Message, StringComparison.Ordinal);
        Assert.Null(refused.InnerException);
        Assert.Equal(before, await RowsAsync(owner, schema));

        // A dump that is not pg_dump's format: pg_restore refuses it and nothing changes.
        refused = await Assert.ThrowsAsync<ProjectRowsRestoreException>(() =>
            restore.RestoreAsync(id, fingerprint, OrvanoAppFactory.TestPgToolsPath, Writer("not a dump"u8.ToArray()), CommitAsync, Cancel));
        Assert.Equal("load_failed", refused.Reason);
        Assert.Equal(before, await RowsAsync(owner, schema));
    }

    /// <summary>The grant AC-13 names: the test owner login is no superuser, so it needs it to set the replication role.</summary>
    private Task GrantReplicationRoleAsync(string owner) =>
        ExecuteAsync(postgres.SuperuserConnectionString,
            $"GRANT SET ON PARAMETER session_replication_role TO \"{new NpgsqlConnectionStringBuilder(owner).Username}\"", Cancel);

    private static Task CommitAsync(System.Data.Common.DbConnection connection, System.Data.Common.DbTransaction transaction, ProjectRowsRestored restored) => transaction.CommitAsync(Cancel);

    private static Func<Stream, CancellationToken, Task> Writer(byte[] dump) => async (stream, token) =>
    {
        await using var source = new MemoryStream(dump);
        await source.CopyToAsync(stream, token);
    };

    private static async Task<byte[]> DumpAsync(OrvanoAppFactory host, string schema)
    {
        using var dump = new MemoryStream();
        var exit = await host.Services.GetRequiredService<PgTools>().RunAsync(OrvanoAppFactory.TestPgToolsPath, "pg_dump",
            ["--format=custom", $"--schema={schema}"], null, (output, token) => output.CopyToAsync(dump, token), Cancel);
        Assert.Equal(0, exit);
        return dump.ToArray();
    }

    /// <summary>Every row of the project's <c>notes</c> as JSON, by ID.</summary>
    private static Task<List<string>> RowsAsync(string owner, string schema) =>
        ColumnAsync(owner, $"SELECT row_to_json(n)::text FROM \"{schema}\".notes n ORDER BY id", Cancel);

    private static Task AsOwnerAsync(string owner, ProjectId project, string sql) =>
        ExecuteAsync(owner, $"BEGIN; SET LOCAL ROLE \"{ProjectSchema.OwnerRole(project)}\"; {sql}; COMMIT", Cancel);
}
