using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Orvano.Infrastructure.Database;
using static Orvano.IntegrationTests.PermissionTestSupport;
using static Orvano.IntegrationTests.SqlTestSupport;
using static Orvano.IntegrationTests.TenancyTestHelpers;

namespace Orvano.IntegrationTests;

/// <summary>
/// What a console login may still call in Postgres itself (spec 0101, AC-2): no function that reaches past its own
/// project, no volatile function nobody looked at, and no console at all where that cannot be ensured.
/// </summary>
public sealed class SqlFunctionCatalogTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    // Every volatile function of pg_catalog a plain login can run on Postgres 17, each reviewed and found to reach no
    // other project: it only reads or stays in its session, or it needs a right the login lacks (superuser, replication,
    // ownership, the target session's own login), a transaction that may write, an internal argument or binary upgrade
    // mode. A Postgres that adds one fails the test below until someone looks at it.
    private static readonly HashSet<string> Reviewed = [.. """
        amvalidate array_sample array_shuffle bernoulli binary_upgrade_add_sub_rel_state binary_upgrade_create_empty_extension
        binary_upgrade_logical_slot_has_caught_up binary_upgrade_replorigin_advance binary_upgrade_set_missing_value binary_upgrade_set_next_array_pg_type_oid
        binary_upgrade_set_next_attribute_versions binary_upgrade_set_next_heap_pg_class_oid binary_upgrade_set_next_heap_relfilenode
        binary_upgrade_set_next_index_pg_class_oid binary_upgrade_set_next_index_relfilenode binary_upgrade_set_next_multirange_array_pg_type_oid
        binary_upgrade_set_next_multirange_pg_type_oid binary_upgrade_set_next_pg_authid_oid binary_upgrade_set_next_pg_enum_oid
        binary_upgrade_set_next_pg_tablespace_oid binary_upgrade_set_next_pg_type_oid binary_upgrade_set_next_toast_pg_class_oid
        binary_upgrade_set_next_toast_relfilenode binary_upgrade_set_record_init_privs brin_desummarize_range brin_summarize_new_values brin_summarize_range
        brinhandler bthandler clock_timestamp current_query currtid2 currval cursor_to_xml cursor_to_xmlschema dsnowball_init dsnowball_lexize gen_random_uuid
        gin_clean_pending_list ginhandler gisthandler hashhandler heap_tableam_handler lastval lo_close lo_creat lo_create lo_from_bytea lo_get lo_lseek
        lo_lseek64 lo_open lo_put lo_tell lo_tell64 lo_truncate lo_truncate64 lo_unlink loread lowrite nextval orvano_uuid_v7 pg_available_wal_summaries pg_blocking_pids
        pg_cancel_backend pg_collation_actual_version pg_control_checkpoint pg_control_init pg_control_recovery pg_control_system
        pg_copy_logical_replication_slot pg_copy_physical_replication_slot pg_create_logical_replication_slot pg_create_physical_replication_slot
        pg_current_wal_flush_lsn pg_current_wal_insert_lsn pg_current_wal_lsn pg_database_collation_actual_version pg_database_size pg_drop_replication_slot
        pg_export_snapshot pg_extension_config_dump pg_get_multixact_members pg_get_wait_events pg_get_wal_replay_pause_state pg_get_wal_resource_managers
        pg_get_wal_summarizer_state pg_import_system_collations pg_indexes_size pg_is_in_recovery pg_is_wal_replay_paused pg_isolation_test_session_is_blocked
        pg_jit_available pg_last_committed_xact pg_last_wal_receive_lsn pg_last_wal_replay_lsn pg_last_xact_replay_timestamp pg_lock_status
        pg_logical_slot_get_binary_changes pg_logical_slot_get_changes pg_logical_slot_peek_binary_changes pg_logical_slot_peek_changes pg_nextoid
        pg_notification_queue_usage pg_partition_ancestors pg_partition_tree pg_prepared_xact pg_relation_size pg_replication_slot_advance
        pg_safe_snapshot_blocking_pids pg_sequence_last_value pg_sleep pg_sleep_for pg_sleep_until pg_stat_clear_snapshot pg_stat_force_next_flush
        pg_stat_get_io pg_stat_get_recovery_prefetch pg_stat_get_xact_blocks_fetched pg_stat_get_xact_blocks_hit pg_stat_get_xact_function_calls
        pg_stat_get_xact_function_self_time pg_stat_get_xact_function_total_time pg_stat_get_xact_numscans pg_stat_get_xact_tuples_deleted
        pg_stat_get_xact_tuples_fetched pg_stat_get_xact_tuples_hot_updated pg_stat_get_xact_tuples_inserted pg_stat_get_xact_tuples_newpage_updated
        pg_stat_get_xact_tuples_returned pg_stat_get_xact_tuples_updated pg_stop_making_pinned_objects pg_sync_replication_slots pg_table_size
        pg_tablespace_size pg_terminate_backend pg_total_relation_size pg_wal_summary_contents pg_xact_commit_timestamp pg_xact_commit_timestamp_origin
        pg_xact_status plpgsql_call_handler plpgsql_inline_handler plpgsql_validator query_to_xml query_to_xml_and_xmlschema query_to_xmlschema random
        random_normal set_config setseed setval spghandler system timeofday ts_rewrite ts_stat txid_status
        """.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)];

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("SELECT pg_advisory_lock(87215053033039)")]
    [InlineData("SELECT pg_try_advisory_lock_shared(1, 2)")]
    [InlineData("SELECT pg_advisory_xact_lock(hashtext('orvano.setup'))")]
    [InlineData("SELECT pg_advisory_unlock_all()")]
    [InlineData("SELECT pg_logical_emit_message(false, 'a', 'b')")]
    public async Task A_query_cannot_take_a_lock_every_project_shares(string sql)
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "keep");

        var refused = await client.SqlProblemAsync(admin, project, sql, HttpStatusCode.UnprocessableEntity, "db.sql_failed");

        Assert.Equal("42501", Assert.Single(refused.GetProperty("errors").EnumerateArray()).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Every_volatile_function_the_login_can_run_was_reviewed()
    {
        var (host, _, admin) = await StartWithRowsAsync(postgres, Cancel);
        await using var _h = host;
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "keep");
        await using var opened = await OpenSqlLoginAsync(host, project);

        var callable = new SortedSet<string>(StringComparer.Ordinal);
        await using var command = new NpgsqlCommand("""
            SELECT DISTINCT p.proname::text FROM pg_catalog.pg_proc p
            WHERE p.provolatile = 'v' AND p.prokind = 'f' AND p.prorettype NOT IN ('pg_catalog.trigger'::regtype, 'pg_catalog.event_trigger'::regtype)
              AND pg_catalog.has_function_privilege(p.oid, 'EXECUTE') AND pg_catalog.has_schema_privilege(p.pronamespace, 'USAGE')
            """, opened.Connection);
        await using var reader = await command.ExecuteReaderAsync(Cancel);
        while (await reader.ReadAsync(Cancel))
        {
            callable.Add(reader.GetString(0));
        }

        Assert.Empty(callable.Except(Reviewed));
    }

    [Fact]
    public async Task The_console_is_off_until_an_administrator_runs_the_statement_and_the_rest_works()
    {
        var owner = await postgres.CreateUntouchedDatabaseAsync();
        await using var host = await PipelineTestHost.Create(owner, settings: AuthTestSupport.Settings(null), consumers: false).StartAsync(Cancel);
        var admin = await host.ClaimAsAdminAsync(Cancel);
        using var client = host.Client();
        var project = await client.NotesWithRowsAsync(admin, "keep");

        var off = await client.SqlProblemAsync(admin, project, "SELECT 1", HttpStatusCode.ServiceUnavailable, "db.sql_unavailable");
        Assert.Contains("administrator", off.GetProperty("detail").GetString(), StringComparison.Ordinal);

        var login = new NpgsqlConnectionStringBuilder(owner).Username!;
        await ExecuteAsync(postgres.SuperuserFor(owner), PostgresFixture.AdministratorStatement(login), Cancel);

        // At once, with no restart, and the server's own locks still work.
        Assert.Equal([["1"]], RowsOf(await client.RunSqlAsync(admin, project, "SELECT 1")));
        await client.NotesWithRowsAsync(admin, "another");
    }

    [Fact]
    public async Task A_superuser_owner_needs_no_administrator_and_a_second_start_changes_nothing()
    {
        await ExecuteAsync(postgres.SuperuserConnectionString, "CREATE DATABASE superowned", Cancel);
        var owner = new NpgsqlConnectionStringBuilder(postgres.SuperuserConnectionString) { Database = "superowned" }.ConnectionString;
        for (var start = 0; start < 2; start++)
        {
            await using var host = await PipelineTestHost.Create(owner, settings: AuthTestSupport.Settings(null), consumers: false).StartAsync(Cancel);
            var app = host.Services.GetRequiredService<DatabaseLogins>().AppUser;
            Assert.Equal(0L, await ScalarAsync<long>(owner, "SELECT count(*) FROM pg_proc WHERE proname ~ '^pg_(try_)?advisory_' AND has_function_privilege('public', oid, 'EXECUTE')", Cancel));
            Assert.Equal(0L, await ScalarAsync<long>(owner, $"SELECT count(*) FROM pg_proc WHERE proname ~ '^pg_(try_)?advisory_' AND NOT has_function_privilege('{app}', oid, 'EXECUTE')", Cancel));
        }
    }
}
