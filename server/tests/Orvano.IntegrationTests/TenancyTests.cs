using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Core;
using Orvano.Infrastructure.Database;
using Orvano.Infrastructure.Tenancy;
using Orvano.Modules.Projects.Provisioning;
using Orvano.Wire;
using Orvano.Wire.Events;
using Orvano.Wire.Ids;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// Projects are walled off inside Postgres: one schema and two roles each, created atomically with their event and
/// audit row, and a tenant transaction that reaches nothing else (spec 0005, AC-5, AC-10, AC-11, AC-12, AC-14).
/// </summary>
public sealed class TenancyTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private OrvanoAppFactory _factory = null!;
    private OrganizationId _organization;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private IServiceProvider Services => _factory.Services;

    private string Owner => postgres.ConnectionString;

    private string AppLogin => new NpgsqlConnectionStringBuilder(Owner) { Username = "orvano_owner_app", Password = AppPassword }.ConnectionString;

    private string AppPassword => Services.GetRequiredService<DatabaseLogins>().AppPassword;

    public async ValueTask InitializeAsync()
    {
        _factory = await new OrvanoAppFactory(postgres.ConnectionString, configureServices: services => services.AddEvents(NoteAdded)).StartAsync(Cancel);
        _organization = await SeedOrganizationAsync(Owner, Cancel);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    // ---- AC-5: schemas, tables and names -------------------------------------------------------------------

    [Fact]
    public async Task Startup_creates_the_core_and_projects_schemas_with_snake_case_names_and_uuid_ids()
    {
        var tables = await ColumnAsync(Owner,
            "SELECT schemaname || '.' || tablename FROM pg_tables WHERE schemaname IN ('core', 'projects') ORDER BY 1", Cancel);
        Assert.Equal(
            ["core.__ef_migrations_history", "core.audit_events", "core.data_keys", "core.dead_events", "core.event_cursors", "core.event_log_state",
             "core.events", "core.idempotency_keys", "core.jobs", "core.outbox_events", "core.schedules",
             "projects.__ef_migrations_history", "projects.api_keys", "projects.members", "projects.organizations", "projects.platforms", "projects.projects"],
            tables);

        var badNames = await ColumnAsync(Owner, """
            SELECT table_name || '.' || column_name FROM information_schema.columns
            WHERE table_schema IN ('core', 'projects') AND table_name <> '__ef_migrations_history'
              AND (column_name !~ '^[a-z][a-z0-9_]*$' OR table_name !~ '^[a-z][a-z0-9_]*$')
            """, Cancel);
        Assert.Empty(badNames);

        var idColumns = await ColumnAsync(Owner, """
            SELECT DISTINCT data_type FROM information_schema.columns
            WHERE table_schema IN ('core', 'projects') AND table_name <> '__ef_migrations_history'
              AND (column_name = 'id' OR column_name ~ '_id$') AND column_name <> 'target_id'
              AND NOT (table_name = 'event_log_state' AND column_name = 'id')  -- spec 0008: a boolean that keeps the table to one row
              AND NOT (table_name = 'data_keys' AND column_name = 'master_key_id')  -- spec 0009: 16 hex characters derived from a key, not a row ID
            """, Cancel);
        Assert.Equal(["uuid"], idColumns);

        Assert.Empty(await ColumnAsync(Owner, "SELECT tablename FROM pg_tables WHERE schemaname = 'public'", Cancel));
    }

    // ---- AC-10: provisioning ------------------------------------------------------------------------------

    [Fact]
    public async Task Creating_a_project_commits_the_row_roles_schema_event_and_audit_row_together()
    {
        var project = await CreatedProjectAsync(Services, _organization, "  Shop  ", Cancel);
        var schema = ProjectSchema.SchemaName(project, DatabaseId.DefaultOf(project));

        Assert.Equal("Shop", await ScalarAsync<string>(Owner, "SELECT name FROM projects.projects WHERE id = $1", Cancel, project.Value));
        Assert.Equal(1L, await ScalarAsync<long>(Owner, "SELECT count(*) FROM pg_namespace WHERE nspname = $1", Cancel, schema));

        var roles = await ColumnAsync(Owner,
            "SELECT rolname || ':' || rolcanlogin || ':' || rolinherit || ':' || rolsuper || ':' || rolbypassrls FROM pg_roles WHERE rolname LIKE $1 ORDER BY 1",
            Cancel, schema + "%");
        // The SQL console's login (spec 0039) is the one role that may log in.
        Assert.Equal([$"{schema}_api:false:false:false:false", $"{schema}_owner:false:false:false:false", $"{schema}_sql:true:false:false:false"], roles);

        var outbox = await ColumnAsync(Owner,
            "SELECT type || '|' || organization_id || '|' || actor_type || '|' || actor_id || '|' || payload::text FROM core.outbox_events WHERE project_id = $1",
            Cancel, project.Value);
        var expectedPayload = $$"""{"name": "Shop", "project_id": "{{project}}", "organization_id": "{{_organization}}"}""";
        Assert.Equal([$"project.created|{_organization.Value}|account|{TestActor.Id}|{expectedPayload}"], outbox);

        var audit = await ColumnAsync(Owner,
            "SELECT action || '|' || target_type || '|' || target_id || '|' || actor_name || '|' || diff::text FROM core.audit_events WHERE project_id = $1",
            Cancel, project.Value);
        Assert.Equal([$"project.created|project|{project}|{TestActor.Name}|{{\"after\": {{\"name\": \"Shop\"}}, \"before\": null}}"], audit);
    }

    [Fact]
    public async Task A_name_taken_in_the_organization_ignoring_case_is_refused_and_creates_nothing()
    {
        await CreatedProjectAsync(Services, _organization, "Store", Cancel);
        var before = await CountProjectObjectsAsync();

        var result = await CreateProjectAsync(Services, _organization, "store", Cancel);

        Assert.IsType<CreateProjectResult.NameTaken>(result);
        Assert.Equal(before, await CountProjectObjectsAsync());

        var other = await SeedOrganizationAsync(Owner, Cancel);
        Assert.IsType<CreateProjectResult.Created>(await CreateProjectAsync(Services, other, "Store", Cancel));
    }

    [Fact]
    public async Task An_unknown_organization_or_a_bad_name_creates_nothing()
    {
        var before = await CountProjectObjectsAsync();

        Assert.IsType<CreateProjectResult.OrganizationNotFound>(await CreateProjectAsync(Services, OrganizationId.New(), "Lost", Cancel));
        Assert.IsType<CreateProjectResult.InvalidName>(await CreateProjectAsync(Services, _organization, "   ", Cancel));
        Assert.Equal(before, await CountProjectObjectsAsync());
    }

    [Fact]
    public async Task When_the_outbox_insert_fails_no_row_role_or_schema_is_left()
    {
        await using var failing = await new OrvanoAppFactory(Owner, configureServices: services =>
            services.AddScoped<IOutboxWriter, FailingOutboxWriter>()).StartAsync(Cancel);
        var before = await CountProjectObjectsAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateProjectAsync(failing.Services, _organization, "Doomed", Cancel));

        Assert.Equal(before, await CountProjectObjectsAsync());
        Assert.Equal(0L, await ScalarAsync<long>(Owner, "SELECT count(*) FROM projects.projects WHERE name = 'Doomed'", Cancel));
    }

    // ---- AC-11: isolation ---------------------------------------------------------------------------------

    [Fact]
    public async Task Each_project_sees_its_own_table()
    {
        var a = await CreatedProjectAsync(Services, _organization, "Alpha", Cancel);
        var b = await CreatedProjectAsync(Services, _organization, "Beta", Cancel);

        foreach (var (project, label) in new[] { (a, "a"), (b, "b") })
        {
            await using var tx = await BeginAsync(project, TenantAccess.Bypass);
            await TxExecuteAsync(tx, "CREATE TABLE notes (body text)");
            await TxExecuteAsync(tx, $"INSERT INTO notes VALUES ('{label}')");
            await tx.CommitAsync(Cancel);
        }

        foreach (var (project, label) in new[] { (a, "a"), (b, "b") })
        {
            await using var tx = await BeginAsync(project, TenantAccess.Bypass);
            Assert.Equal(label, await TxScalarAsync<string>(tx, "SELECT string_agg(body, ',') FROM notes"));
            Assert.Equal(ProjectSchema.OwnerRole(project), await TxScalarAsync<string>(tx, "SELECT current_user"));
        }
    }

    [Theory]
    [InlineData(TenantAccess.Rules)]
    [InlineData(TenantAccess.Bypass)]
    public async Task A_tenant_role_cannot_reach_another_project_a_module_schema_or_public(TenantAccess access)
    {
        var a = await CreatedProjectAsync(Services, _organization, "Isolated " + access, Cancel);
        var b = await CreatedProjectAsync(Services, _organization, "Neighbour " + access, Cancel);
        await using (var setup = await BeginAsync(b, TenantAccess.Bypass))
        {
            await TxExecuteAsync(setup, "CREATE TABLE secrets (body text)");
            await setup.CommitAsync(Cancel);
        }

        var otherSchema = ProjectSchema.SchemaName(b, DatabaseId.DefaultOf(b));
        string[] forbidden =
        [
            $"SELECT * FROM {otherSchema}.secrets",
            $"INSERT INTO {otherSchema}.secrets VALUES ('x')",
            "SELECT * FROM projects.projects",
            "SELECT * FROM core.audit_events",
            "SELECT * FROM core.outbox_events",
            "CREATE TABLE public.leak (x int)",
        ];

        foreach (var sql in forbidden)
        {
            await using var tx = await BeginAsync(a, access);
            await AssertPostgresErrorAsync(PostgresErrorCodes.InsufficientPrivilege, () => TxExecuteAsync(tx, sql));
        }
    }

    [Fact]
    public async Task Only_the_owner_role_can_create_a_table_in_its_schema()
    {
        var project = await CreatedProjectAsync(Services, _organization, "Builder", Cancel);

        await using (var api = await BeginAsync(project, TenantAccess.Rules))
        {
            await AssertPostgresErrorAsync(PostgresErrorCodes.InsufficientPrivilege, () => TxExecuteAsync(api, "CREATE TABLE things (x int)"));
        }

        await using var owner = await BeginAsync(project, TenantAccess.Bypass);
        await TxExecuteAsync(owner, "CREATE TABLE things (x int)");
        await owner.CommitAsync(Cancel);
    }

    [Fact]
    public async Task A_project_without_roles_is_reported_as_not_provisioned()
    {
        var exception = await Assert.ThrowsAsync<ProjectNotProvisionedException>(() => BeginAsync(ProjectId.New(), TenantAccess.Rules));

        Assert.IsType<PostgresException>(exception.InnerException);
    }

    // ---- AC-12: settings live for one transaction ---------------------------------------------------------

    [Fact]
    public async Task A_tenant_transaction_sets_everything_and_leaves_nothing_on_the_pooled_connection()
    {
        await using var single = await new OrvanoAppFactory(new NpgsqlConnectionStringBuilder(Owner) { MaxPoolSize = 1 }.ConnectionString).StartAsync(Cancel);
        var project = await CreatedProjectAsync(single.Services, _organization, "Leakproof", Cancel);
        var tenantDatabase = TenantDatabaseOf(single.Services);
        var appLogin = single.Services.GetRequiredService<NpgsqlDataSource>();

        foreach (var commit in new[] { true, false })
        {
            int pid;
            await using (var tx = await tenantDatabase.BeginAsync(project, DatabaseId.DefaultOf(project), TenantAccess.Rules, """{"sub":"usr_1"}""", Cancel))
            {
                pid = await TxScalarAsync<int>(tx, "SELECT pg_backend_pid()");
                Assert.Equal(ProjectSchema.ApiRole(project), await TxScalarAsync<string>(tx, "SELECT current_user"));
                Assert.Equal(project.Value.ToString(), await TxScalarAsync<string>(tx, "SELECT current_setting('orvano.project_id')"));
                Assert.Equal("""{"sub":"usr_1"}""", await TxScalarAsync<string>(tx, "SELECT current_setting('orvano.claims')"));
                Assert.Equal($"\"{ProjectSchema.SchemaName(project, DatabaseId.DefaultOf(project))}\"", await TxScalarAsync<string>(tx, "SELECT current_setting('search_path')"));
                Assert.Equal("15s", await TxScalarAsync<string>(tx, "SELECT current_setting('statement_timeout')"));
                Assert.Equal("5s", await TxScalarAsync<string>(tx, "SELECT current_setting('lock_timeout')"));

                if (commit)
                {
                    await tx.CommitAsync(Cancel);
                }
                else
                {
                    await tx.RollbackAsync(Cancel);
                }
            }

            await using var connection = await appLogin.OpenConnectionAsync(Cancel);
            await using var command = new NpgsqlCommand("""
                SELECT pg_backend_pid(), current_user, coalesce(current_setting('orvano.project_id', true), ''),
                       coalesce(current_setting('orvano.claims', true), ''), current_setting('search_path'), current_setting('statement_timeout')
                """, connection);
            await using var reader = await command.ExecuteReaderAsync(Cancel);
            Assert.True(await reader.ReadAsync(Cancel));
            Assert.Equal(pid, reader.GetInt32(0));
            Assert.Equal("orvano_owner_app", reader.GetString(1));
            Assert.Equal("", reader.GetString(2));
            Assert.Equal("", reader.GetString(3));
            Assert.Equal("\"$user\", public", reader.GetString(4));
            Assert.Equal("0", reader.GetString(5));
        }
    }

    [Fact]
    public async Task A_statement_past_its_timeout_is_cancelled()
    {
        await using var quick = await new OrvanoAppFactory(Owner, settings: new Dictionary<string, string>
        {
            ["Database:Tenant:RulesStatementTimeout"] = "00:00:01",
        }).StartAsync(Cancel);
        var project = await CreatedProjectAsync(quick.Services, _organization, "Sleepy", Cancel);

        await using var tx = await TenantDatabaseOf(quick.Services).BeginAsync(project, DatabaseId.DefaultOf(project), TenantAccess.Rules, null, Cancel);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();

        await AssertPostgresErrorAsync(PostgresErrorCodes.QueryCanceled, () => TxExecuteAsync(tx, "SELECT pg_sleep(20)"));
        Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds, 0.5, 5);
    }

    // ---- AC-14: the writers --------------------------------------------------------------------------------

    [Fact]
    public async Task The_writers_refuse_to_write_without_the_callers_open_transaction()
    {
        await using var scope = Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        var outbox = scope.ServiceProvider.GetRequiredService<IOutboxWriter>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
        await using var connection = await Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
        await using var other = await Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
        await using var otherTransaction = await other.BeginTransactionAsync(Cancel);

        await Assert.ThrowsAsync<InvalidOperationException>(() => WriteEventAsync(outbox, connection, null!));
        await Assert.ThrowsAsync<InvalidOperationException>(() => WriteEventAsync(outbox, connection, otherTransaction));
        await Assert.ThrowsAsync<InvalidOperationException>(() => audit.WriteAsync(connection, null!, Entry(), Cancel));
    }

    // Spec 0010, AC-6: a failed sign in is audited with no caller set; the anonymous row never reads the actor.
    [Fact]
    public async Task An_anonymous_audit_row_is_written_without_a_caller_and_keeps_the_request_ip_and_id()
    {
        await using var scope = Services.CreateAsyncScope();
        var request = RequestId.New();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().SetRequest(request, System.Net.IPAddress.Parse("203.0.113.7"));
        var audit = scope.ServiceProvider.GetRequiredService<IAuditWriter>();
        var marker = OrganizationId.New();

        await using (var connection = await Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel))
        await using (var transaction = await connection.BeginTransactionAsync(Cancel))
        {
            // Without the flag the writer reads the actor, which no one set.
            await Assert.ThrowsAsync<InvalidOperationException>(() => audit.WriteAsync(connection, transaction, Entry(marker), Cancel));
            await audit.WriteAsync(connection, transaction, Entry(marker) with { Anonymous = true }, Cancel);
            await transaction.CommitAsync(Cancel);
        }

        Assert.Equal(
            $"anonymous|||203.0.113.7|{request.Value}",
            await ScalarAsync<string>(Owner, "SELECT concat_ws('|', actor_type, coalesce(actor_id::text, ''), coalesce(actor_name, ''), host(ip), request_id) FROM core.audit_events WHERE organization_id = $1", Cancel, marker.Value));
    }

    [Fact]
    public async Task The_outbox_writer_refuses_an_event_that_was_never_registered_and_writes_no_row()
    {
        await using var scope = Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        var outbox = scope.ServiceProvider.GetRequiredService<IOutboxWriter>();
        var stray = new EventDefinition<Actor>("note.strayed", "A stray note", "Never registered.", OrvanoJsonContext.Default.Actor);
        await using var connection = await Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            outbox.WriteAsync(connection, transaction, stray, null, null, null, Actor.System, TimeProvider.System.GetUtcNow(), Cancel));
        await transaction.CommitAsync(Cancel);

        Assert.Equal("The event 'note.strayed' is not registered. Add it with AddEvents.", refused.Message);
        Assert.Equal(0L, await ScalarAsync<long>(Owner, "SELECT count(*) FROM core.outbox_events WHERE type = 'note.strayed'", Cancel));
    }

    [Fact]
    public async Task Writer_rows_roll_back_with_the_callers_transaction()
    {
        await using var scope = Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(Actor.System);
        var marker = OrganizationId.New();

        await using (var connection = await Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel))
        await using (var transaction = await connection.BeginTransactionAsync(Cancel))
        {
            await WriteEventAsync(scope.ServiceProvider.GetRequiredService<IOutboxWriter>(), connection, transaction, marker);
            await scope.ServiceProvider.GetRequiredService<IAuditWriter>().WriteAsync(connection, transaction, Entry(marker), Cancel);
            await transaction.RollbackAsync(Cancel);
        }

        Assert.Equal(0L, await ScalarAsync<long>(Owner, "SELECT count(*) FROM core.outbox_events WHERE organization_id = $1", Cancel, marker.Value));
        Assert.Equal(0L, await ScalarAsync<long>(Owner, "SELECT count(*) FROM core.audit_events WHERE organization_id = $1", Cancel, marker.Value));
    }

    [Theory]
    [InlineData("SELECT * FROM core.outbox_events")]
    [InlineData("UPDATE core.outbox_events SET type = 'x.y'")]
    [InlineData("UPDATE core.audit_events SET action = 'x.y'")]
    [InlineData("DELETE FROM core.audit_events")]
    [InlineData("TRUNCATE core.outbox_events")]
    [InlineData("TRUNCATE core.audit_events")]
    public async Task The_app_login_can_only_insert_into_the_outbox_and_only_insert_into_and_read_the_audit_log(string sql) =>
        await AssertPostgresErrorAsync(PostgresErrorCodes.InsufficientPrivilege, () => ExecuteAsync(AppLogin, sql, Cancel));

    [Fact]
    public async Task Inside_a_tenant_transaction_the_writers_work_while_the_tenant_role_cannot_touch_core()
    {
        var project = await CreatedProjectAsync(Services, _organization, "Writer", Cancel);

        await using (var direct = await BeginAsync(project, TenantAccess.Bypass))
        {
            await AssertPostgresErrorAsync(PostgresErrorCodes.InsufficientPrivilege, () =>
                TxExecuteAsync(direct, "INSERT INTO core.outbox_events (id, type, actor_type, payload, occurred_at) VALUES (gen_random_uuid(), 'x.y', 'system', '{}', now())"));
        }

        await using var scope = Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(TestActor, _organization, project);
        var outbox = scope.ServiceProvider.GetRequiredService<IOutboxWriter>();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditWriter>();

        await using (var tx = await BeginAsync(project, TenantAccess.Rules))
        {
            await tx.RunAsPlatformAsync(async (connection, transaction) =>
            {
                Assert.Equal("orvano_owner_app", await TxScalarAsync<string>(tx, "SELECT current_user"));
                Assert.Equal("pg_catalog", await TxScalarAsync<string>(tx, "SELECT current_setting('search_path')"));
                await WriteEventAsync(outbox, connection, transaction, _organization, project);
                await audit.WriteAsync(connection, transaction, Entry(_organization, project), Cancel);
            }, Cancel);

            Assert.Equal(ProjectSchema.ApiRole(project), await TxScalarAsync<string>(tx, "SELECT current_user"));
            Assert.Equal($"\"{ProjectSchema.SchemaName(project, DatabaseId.DefaultOf(project))}\"", await TxScalarAsync<string>(tx, "SELECT current_setting('search_path')"));
            await tx.CommitAsync(Cancel);
        }

        Assert.Equal(1L, await ScalarAsync<long>(Owner, "SELECT count(*) FROM core.outbox_events WHERE project_id = $1 AND type = 'note.added'", Cancel, project.Value));
        Assert.Equal(1L, await ScalarAsync<long>(Owner, "SELECT count(*) FROM core.audit_events WHERE project_id = $1 AND action = 'note.added'", Cancel, project.Value));
    }

    [Fact]
    public async Task A_failed_platform_callback_leaves_the_transaction_only_able_to_roll_back()
    {
        var project = await CreatedProjectAsync(Services, _organization, "Broken", Cancel);
        await using var tx = await BeginAsync(project, TenantAccess.Rules);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tx.RunAsPlatformAsync((_, _) => throw new InvalidOperationException("boom"), Cancel));

        await Assert.ThrowsAsync<InvalidOperationException>(() => tx.CommitAsync(Cancel));
        await tx.RollbackAsync(Cancel);
    }

    // ---- Value sourcing: where each setting and recorded value comes from (verify.md) ---------------------

    [Fact]
    public async Task Rules_access_runs_as_the_api_role_and_bypass_access_as_the_owner_role()
    {
        var project = await CreatedProjectAsync(Services, _organization, "Roles", Cancel);

        await using (var rules = await BeginAsync(project, TenantAccess.Rules))
        {
            Assert.Equal(ProjectSchema.ApiRole(project), await TxScalarAsync<string>(rules, "SELECT current_user"));
        }

        await using var bypass = await BeginAsync(project, TenantAccess.Bypass);
        Assert.Equal(ProjectSchema.OwnerRole(project), await TxScalarAsync<string>(bypass, "SELECT current_user"));
    }

    [Theory]
    [InlineData(TenantAccess.Rules, "2s")]
    [InlineData(TenantAccess.Bypass, "7s")]
    public async Task The_timeouts_follow_the_configured_settings_for_each_access_mode(TenantAccess access, string statementTimeout)
    {
        await using var tuned = await new OrvanoAppFactory(Owner, settings: new Dictionary<string, string>
        {
            ["Database:Tenant:RulesStatementTimeout"] = "00:00:02",
            ["Database:Tenant:BypassStatementTimeout"] = "00:00:07",
            ["Database:Tenant:LockTimeout"] = "00:00:03",
        }).StartAsync(Cancel);
        var project = await CreatedProjectAsync(tuned.Services, _organization, "Tuned", Cancel);

        await using var tx = await TenantDatabaseOf(tuned.Services).BeginAsync(project, DatabaseId.DefaultOf(project), access, null, Cancel);

        Assert.Equal(statementTimeout, await TxScalarAsync<string>(tx, "SELECT current_setting('statement_timeout')"));
        Assert.Equal("3s", await TxScalarAsync<string>(tx, "SELECT current_setting('lock_timeout')"));
    }

    [Fact]
    public async Task The_claims_setting_holds_the_given_json_or_an_empty_object_when_none_is_given()
    {
        var project = await CreatedProjectAsync(Services, _organization, "Claims", Cancel);
        var tenantDatabase = TenantDatabaseOf(Services);
        const string Claims = """{"sub":"usr_1","role":"editor"}""";

        await using (var withClaims = await tenantDatabase.BeginAsync(project, DatabaseId.DefaultOf(project), TenantAccess.Rules, Claims, Cancel))
        {
            Assert.Equal(Claims, await TxScalarAsync<string>(withClaims, "SELECT current_setting('orvano.claims')"));
        }

        await using var withoutClaims = await tenantDatabase.BeginAsync(project, DatabaseId.DefaultOf(project), TenantAccess.Rules, null, Cancel);
        Assert.Equal("{}", await TxScalarAsync<string>(withoutClaims, "SELECT current_setting('orvano.claims')"));
    }

    [Theory]
    [InlineData(ActorType.System)]
    [InlineData(ActorType.Account)]
    public async Task The_outbox_and_audit_rows_record_the_actor_from_the_tenant_context(ActorType type)
    {
        var actor = type == ActorType.System ? Actor.System : new Actor(ActorType.Account, Guid.CreateVersion7(), "ada@orvano.example.com");
        var marker = OrganizationId.New();
        await using var scope = Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantContextHolder>().Set(actor);

        await using (var connection = await Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel))
        await using (var transaction = await connection.BeginTransactionAsync(Cancel))
        {
            await WriteEventAsync(scope.ServiceProvider.GetRequiredService<IOutboxWriter>(), connection, transaction, marker);
            await scope.ServiceProvider.GetRequiredService<IAuditWriter>().WriteAsync(connection, transaction, Entry(marker), Cancel);
            await transaction.CommitAsync(Cancel);
        }

        Assert.Equal([$"{type.ToName()}|{actor.Id}"], await ColumnAsync(Owner,
            "SELECT actor_type || '|' || coalesce(actor_id::text, '') FROM core.outbox_events WHERE organization_id = $1", Cancel, marker.Value));
        Assert.Equal([$"{type.ToName()}|{actor.Id}|{actor.Name}"], await ColumnAsync(Owner,
            "SELECT actor_type || '|' || coalesce(actor_id::text, '') || '|' || coalesce(actor_name, '') FROM core.audit_events WHERE organization_id = $1", Cancel, marker.Value));
    }

    [Fact]
    public async Task The_writers_refuse_to_write_when_the_scope_has_no_actor()
    {
        await using var scope = Services.CreateAsyncScope();
        await using var connection = await Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Cancel);
        await using var transaction = await connection.BeginTransactionAsync(Cancel);

        var outboxError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WriteEventAsync(scope.ServiceProvider.GetRequiredService<IOutboxWriter>(), connection, transaction));
        var auditError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService<IAuditWriter>().WriteAsync(connection, transaction, Entry(), Cancel));

        Assert.Contains("no actor", outboxError.Message, StringComparison.Ordinal);
        Assert.Contains("no actor", auditError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Creating_a_project_stamps_every_time_from_one_clock_read()
    {
        var clock = new SteppingTimeProvider(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero), TimeSpan.FromSeconds(1));
        await using var stepped = await new OrvanoAppFactory(Owner, configureServices: services =>
            services.AddSingleton<TimeProvider>(clock)).StartAsync(Cancel);

        var project = await CreatedProjectAsync(stepped.Services, _organization, "Clocked", Cancel);

        var times = await ColumnAsync(Owner, """
            SELECT DISTINCT to_char(t AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US') FROM (
              SELECT created_at AS t FROM projects.projects WHERE id = $1
              UNION ALL SELECT updated_at FROM projects.projects WHERE id = $1
              UNION ALL SELECT occurred_at FROM core.outbox_events WHERE project_id = $1
              UNION ALL SELECT occurred_at FROM core.audit_events WHERE project_id = $1) stamps
            """, Cancel, project.Value);

        var only = Assert.Single(times);
        Assert.StartsWith("2026-11-29T12:", only, StringComparison.Ordinal);
    }

    // ---- helpers ------------------------------------------------------------------------------------------

    private Task<TenantTransaction> BeginAsync(ProjectId project, TenantAccess access) =>
        TenantDatabaseOf(Services).BeginAsync(project, DatabaseId.DefaultOf(project), access, null, Cancel);

    private static async Task TxExecuteAsync(TenantTransaction tx, string sql)
    {
        await using var command = new NpgsqlCommand(sql, tx.Connection, tx.Transaction);
        await command.ExecuteNonQueryAsync(Cancel);
    }

    private static async Task<T> TxScalarAsync<T>(TenantTransaction tx, string sql)
    {
        await using var command = new NpgsqlCommand(sql, tx.Connection, tx.Transaction);
        return (T)(await command.ExecuteScalarAsync(Cancel))!;
    }

    private async Task<(long Projects, long Roles, long Schemas, long Events, long Audits)> CountProjectObjectsAsync() =>
        (await ScalarAsync<long>(Owner, "SELECT count(*) FROM projects.projects", Cancel),
         await ScalarAsync<long>(Owner, "SELECT count(*) FROM pg_roles WHERE rolname LIKE 'prj\\_%'", Cancel),
         await ScalarAsync<long>(Owner, "SELECT count(*) FROM pg_namespace WHERE nspname LIKE 'prj\\_%'", Cancel),
         await ScalarAsync<long>(Owner, "SELECT count(*) FROM core.outbox_events", Cancel),
         await ScalarAsync<long>(Owner, "SELECT count(*) FROM core.audit_events", Cancel));

    // The tests' own event, registered on their host like a module's.
    private static readonly EventDefinition<Actor> NoteAdded = new("note.added", "A note was added", "Sent by the tenancy tests.", OrvanoJsonContext.Default.Actor);

    private static Task WriteEventAsync(IOutboxWriter outbox, NpgsqlConnection connection, NpgsqlTransaction transaction, OrganizationId? organization = null, ProjectId? project = null) =>
        outbox.WriteAsync(connection, transaction, NoteAdded, organization, project, null, new Actor(ActorType.System, null, null), TimeProvider.System.GetUtcNow(), Cancel);

    private static AuditEntry Entry(OrganizationId? organization = null, ProjectId? project = null) =>
        new("note.added", "note", "note-1", JsonDocument.Parse("""{"before":null,"after":{"body":"hi"}}""").RootElement, organization, project, TimeProvider.System.GetUtcNow());

    private sealed class FailingOutboxWriter : IOutboxWriter
    {
        public Task WriteAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, EventDefinition<T> definition, OrganizationId? organizationId, ProjectId? projectId, string? resource, T payload, DateTimeOffset occurredAt, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The outbox is broken on purpose.");

        public Task WriteManyAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction, EventDefinition<T> definition, OrganizationId? organizationId, ProjectId? projectId,
            IReadOnlyList<(string? Resource, T Payload)> items, DateTimeOffset occurredAt, bool anonymous, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The outbox is broken on purpose.");
    }
}
