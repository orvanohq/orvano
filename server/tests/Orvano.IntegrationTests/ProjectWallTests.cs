using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Events;
using Orvano.Infrastructure.Tenancy;
using Orvano.Wire;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// The second wall on project scoped platform tables (spec 0005, AC-13), and the SQL helper that prints IDs. No such
/// table exists yet, so the tests build a probe table with the same helper a migration uses.
/// </summary>
public sealed class ProjectWallTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private const string WallViolationState = "OR001";

    private readonly ProjectId _a = ProjectId.New();
    private readonly ProjectId _b = ProjectId.New();
    private OrvanoAppFactory _factory = null!;
    private string _owner = "";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private NpgsqlDataSource AppLogin => _factory.Services.GetRequiredService<NpgsqlDataSource>();

    private string AppUser => _factory.Services.GetRequiredService<DatabaseLogins>().AppUser;

    public async ValueTask InitializeAsync()
    {
        _owner = await postgres.CreateDatabaseAsync();
        _factory = await new OrvanoAppFactory(_owner).StartAsync(Cancel);

        var statements = new List<string>
        {
            "CREATE SCHEMA probe",
            "CREATE TABLE probe.items (id uuid PRIMARY KEY, project_id uuid NOT NULL, label text NOT NULL)",
            "CREATE INDEX ix_items_project_id ON probe.items (project_id)",
        };
        statements.AddRange(ProjectWall.Statements("probe", "items"));
        statements.Add($"GRANT USAGE ON SCHEMA probe TO {AppUser}");
        statements.Add($"GRANT SELECT, INSERT, UPDATE, DELETE ON probe.items TO {AppUser}");
        statements.Add($"INSERT INTO probe.items VALUES (gen_random_uuid(), '{_a.Value}', 'a1'), (gen_random_uuid(), '{_a.Value}', 'a2'), (gen_random_uuid(), '{_b.Value}', 'b1')");
        foreach (var statement in statements)
        {
            await ExecuteAsync(_owner, statement, Cancel);
        }
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task With_a_project_set_only_its_rows_are_visible_and_changeable()
    {
        await using var connection = await AppLogin.OpenConnectionAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);
        await SetProjectAsync(connection, transaction, _a);

        Assert.Equal("a1,a2", await ScalarAsync(connection, transaction, "SELECT string_agg(label, ',' ORDER BY label) FROM probe.items"));
        Assert.Equal(0, await NonQueryAsync(connection, transaction, $"UPDATE probe.items SET label = 'x' WHERE project_id = '{_b.Value}'"));
        Assert.Equal(0, await NonQueryAsync(connection, transaction, $"DELETE FROM probe.items WHERE project_id = '{_b.Value}'"));
        Assert.Equal(1, await NonQueryAsync(connection, transaction, $"INSERT INTO probe.items VALUES (gen_random_uuid(), '{_a.Value}', 'a3')"));
        await AssertPostgresErrorAsync(PostgresErrorCodes.InsufficientPrivilege, () =>
            NonQueryAsync(connection, transaction, $"INSERT INTO probe.items VALUES (gen_random_uuid(), '{_b.Value}', 'b2')"));
    }

    [Theory]
    [InlineData("SELECT count(*) FROM probe.items")]
    [InlineData("INSERT INTO probe.items VALUES (gen_random_uuid(), gen_random_uuid(), 'x')")]
    [InlineData("UPDATE probe.items SET label = 'x'")]
    public async Task With_no_project_set_reads_and_writes_fail_loudly(string sql)
    {
        await using var connection = await AppLogin.OpenConnectionAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);

        var error = await AssertPostgresErrorAsync(WallViolationState, () => NonQueryAsync(connection, transaction, sql));
        Assert.Contains("orvano.project_id is not set", error.MessageText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_single_row_save_changes_through_ef_core_is_walled()
    {
        await using (var context = CreateContext(_a))
        {
            context.Items.Add(new ProbeItem { Id = Guid.CreateVersion7(), ProjectId = _a, Label = "ef-a" });
            await context.SaveChangesAsync(Cancel);
        }

        await using (var context = CreateContext(_a))
        {
            context.Items.Add(new ProbeItem { Id = Guid.CreateVersion7(), ProjectId = _b, Label = "ef-b" });
            await AssertPostgresErrorAsync(PostgresErrorCodes.InsufficientPrivilege, () => context.SaveChangesAsync(Cancel));
        }

        await using (var context = CreateContext(null))
        {
            context.Items.Add(new ProbeItem { Id = Guid.CreateVersion7(), ProjectId = _a, Label = "ef-none" });
            await AssertPostgresErrorAsync(WallViolationState, () => context.SaveChangesAsync(Cancel));
        }

        await using var reader = CreateContext(_a);
        await using var transaction = await reader.Database.BeginTransactionAsync(Cancel);
        var labels = await reader.Items.Select(i => i.Label).OrderBy(l => l).ToListAsync(Cancel);
        Assert.Equal(["a1", "a2", "ef-a"], labels);
    }

    [Fact]
    public async Task The_catalog_convention_finds_no_project_scoped_table_without_its_wall_or_index()
    {
        Assert.Empty(await FindUnwalledTablesAsync());

        // The check itself: a table with project_id and app login rights, but no policy and no index, is reported.
        await ExecuteAsync(_owner, "CREATE SCHEMA scratch", Cancel);
        await ExecuteAsync(_owner, "CREATE TABLE scratch.loose (id uuid PRIMARY KEY, project_id uuid NOT NULL)", Cancel);
        await ExecuteAsync(_owner, $"GRANT USAGE ON SCHEMA scratch TO {AppUser}", Cancel);
        await ExecuteAsync(_owner, $"GRANT SELECT ON scratch.loose TO {AppUser}", Cancel);

        Assert.Equal(["scratch.loose: no project_wall policy", "scratch.loose: no index leading with project_id"], await FindUnwalledTablesAsync());
    }

    [Theory]
    [InlineData("00000000-0000-0000-0000-000000000001")]
    [InlineData("ffffffff-ffff-ffff-ffff-ffffffffffff")]
    [InlineData("01890a5d-ac96-774b-bcce-b302099a8057")]
    public async Task The_sql_typeid_helper_prints_the_same_text_as_the_codec(string uuid)
    {
        var expected = OrganizationId.From(Guid.Parse(uuid)).ToString();

        Assert.Equal(expected, await TenancyTestHelpers.ScalarAsync<string>(_owner, "SELECT core.typeid('org', $1)", Cancel, Guid.Parse(uuid)));
    }

    [Fact]
    public async Task The_sql_typeid_helper_matches_new_ids()
    {
        var id = ProjectId.New();

        Assert.Equal(id.ToString(), await TenancyTestHelpers.ScalarAsync<string>(_owner, "SELECT core.typeid('prj', $1)", Cancel, id.Value));
    }

    // Every table with a project_id column that the app login may read, update or delete must carry the
    // project_wall policy with row level security on, and an index that leads with project_id. Exempt (spec 0008):
    // the pipeline's worker reads every project by design, and PipelineTableAllowListTests guards who names them. Spec
    // 0009 adds core.data_keys, guarded by SecretsAllowListTests. Spec 0014 adds core.audit_events, guarded by
    // AuditTableAllowListTests. Spec 0092 adds the backup record (backups.runs, run_projects and restores), guarded by BackupTablesAllowListTests.
    internal static readonly string[] Exempt =
    [
        "backups.restores",     // one run lock orders backups and restores instance wide, so a request checks open restores of every project
        "backups.run_projects", // which projects an instance backup holds; written for every project at once by the backup run
        "backups.runs",         // the instance's backup record: instance runs belong to no project, project reads filter in code
        "core.audit_events", // admins read the audit log across every project; append only, and only the Audit folder names it
        "core.data_keys",    // the instance key has no project, the rewrap job reads every project; useless without the master key
        "core.dead_events",  // parked events of every project, replayed by the consumer that parked them
        "core.events",       // the ordered log every consumer follows across projects
        "core.jobs",         // the job runner claims due jobs of every project
        "core.schedules",    // the scheduler fires due schedules of every project
    ];

    [Fact]
    public void The_exempt_list_names_exactly_the_four_pipeline_tables_the_data_keys_the_audit_log_and_the_backup_record() =>
        Assert.Equal(["backups.restores", "backups.run_projects", "backups.runs", "core.audit_events", "core.data_keys", "core.dead_events", "core.events", "core.jobs", "core.schedules"], Exempt);

    private async Task<List<string>> FindUnwalledTablesAsync() =>
        await ColumnAsync(_owner, """
            WITH scoped AS (
              SELECT c.oid, n.nspname || '.' || c.relname AS name, c.relrowsecurity
              FROM pg_class c
              JOIN pg_namespace n ON n.oid = c.relnamespace
              JOIN pg_attribute a ON a.attrelid = c.oid AND a.attname = 'project_id' AND NOT a.attisdropped
              WHERE c.relkind IN ('r', 'p')
                AND n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'prj\_%'
                AND (has_table_privilege($1, c.oid, 'SELECT') OR has_table_privilege($1, c.oid, 'UPDATE') OR has_table_privilege($1, c.oid, 'DELETE'))
                AND n.nspname || '.' || c.relname <> ALL($2)
            )
            SELECT name || ': no project_wall policy' FROM scoped s
            WHERE NOT s.relrowsecurity OR NOT EXISTS (SELECT 1 FROM pg_policy p WHERE p.polrelid = s.oid AND p.polname = 'project_wall')
            UNION ALL
            SELECT name || ': no index leading with project_id' FROM scoped s
            WHERE NOT EXISTS (
              SELECT 1 FROM pg_index i
              JOIN pg_attribute a ON a.attrelid = s.oid AND a.attnum = i.indkey[0]
              WHERE i.indrelid = s.oid AND a.attname = 'project_id')
            ORDER BY 1 DESC
            """, Cancel, AppUser, Exempt);

    [Fact]
    public async Task The_rows_an_ef_core_context_sees_follow_the_project_in_its_tenant_context()
    {
        Assert.Equal(["a1", "a2"], await LabelsSeenAsync(_a));
        Assert.Equal(["b1"], await LabelsSeenAsync(_b));
    }

    private async Task<List<string>> LabelsSeenAsync(ProjectId project)
    {
        await using var context = CreateContext(project);
        await using var transaction = await context.Database.BeginTransactionAsync(Cancel);
        return await context.Items.Select(i => i.Label).OrderBy(l => l).ToListAsync(Cancel);
    }

    private ProbeDbContext CreateContext(ProjectId? project)
    {
        var tenant = new TenantContextHolder();
        tenant.Set(Actor.System, projectId: project);
        return new ProbeDbContext(new DbContextOptionsBuilder<ProbeDbContext>().UseOrvano(AppLogin, "probe", tenant, new CommitSignals(new PipelineSignals())).Options);
    }

    private static async Task SetProjectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ProjectId project)
    {
        await using var command = new NpgsqlCommand("SELECT set_config('orvano.project_id', $1, true)", connection, transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = project.Value.ToString() });
        await command.ExecuteNonQueryAsync(Cancel);
    }

    private static async Task<int> NonQueryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return await command.ExecuteNonQueryAsync(Cancel);
    }

    private static async Task<string?> ScalarAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return (string?)await command.ExecuteScalarAsync(Cancel);
    }

    private sealed class ProbeDbContext(DbContextOptions<ProbeDbContext> options) : OrvanoDbContext(options)
    {
        public DbSet<ProbeItem> Items => Set<ProbeItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<ProbeItem>().ToTable("items", "probe").Property(i => i.Id).ValueGeneratedNever();
    }

    private sealed class ProbeItem
    {
        public Guid Id { get; set; }

        public ProjectId ProjectId { get; set; }

        public string Label { get; set; } = "";
    }
}
