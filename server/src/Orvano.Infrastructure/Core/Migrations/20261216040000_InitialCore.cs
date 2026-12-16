using System;
using System.Net;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Orvano.Infrastructure.Core.Migrations
{
    /// <inheritdoc />
    internal partial class InitialCore : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "core");

            // The project wall reads this; a missing project is a loud error, never a silent empty result (spec 0005).
            migrationBuilder.Sql("""
                CREATE FUNCTION core.current_project_id() RETURNS uuid LANGUAGE plpgsql STABLE
                  SET search_path = pg_catalog AS $$
                DECLARE v text := current_setting('orvano.project_id', true);
                BEGIN
                  IF v IS NULL OR v = '' THEN
                    RAISE EXCEPTION 'orvano.project_id is not set for this transaction' USING ERRCODE = 'OR001';
                  END IF;
                  RETURN v::uuid;
                END $$;
                """);

            // Prints an ID in its prefixed form for debugging in psql: SELECT core.typeid('prj', id) FROM ...
            migrationBuilder.Sql("""
                CREATE FUNCTION core.typeid(prefix text, id uuid) RETURNS text LANGUAGE plpgsql IMMUTABLE STRICT
                  SET search_path = pg_catalog AS $$
                DECLARE
                  alphabet constant text := '0123456789abcdefghjkmnpqrstvwxyz';
                  bits bit(130) := B'00' || ('x' || encode(uuid_send(id), 'hex'))::bit(128);
                  suffix text := '';
                BEGIN
                  FOR i IN 0..25 LOOP
                    suffix := suffix || substr(alphabet, substring(bits FROM i * 5 + 1 FOR 5)::int + 1, 1);
                  END LOOP;
                  RETURN prefix || '_' || suffix;
                END $$;
                """);

            migrationBuilder.CreateTable(
                name: "audit_events",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: true),
                    project_id = table.Column<Guid>(type: "uuid", nullable: true),
                    actor_type = table.Column<string>(type: "text", nullable: false),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: true),
                    actor_name = table.Column<string>(type: "text", nullable: true),
                    action = table.Column<string>(type: "text", nullable: false),
                    target_type = table.Column<string>(type: "text", nullable: false),
                    target_id = table.Column<string>(type: "text", nullable: true),
                    diff = table.Column<string>(type: "jsonb", nullable: true),
                    ip = table.Column<IPAddress>(type: "inet", nullable: true),
                    request_id = table.Column<Guid>(type: "uuid", nullable: true),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    mcp_tool = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_audit_events", x => x.id);
                    table.CheckConstraint("ck_audit_events_actor", "actor_type IN ('system', 'anonymous') OR actor_id IS NOT NULL");
                    table.CheckConstraint("ck_audit_events_diff", "diff IS NULL OR (jsonb_typeof(diff) = 'object' AND diff ? 'before' AND diff ? 'after' AND diff - 'before' - 'after' = '{}'::jsonb AND jsonb_typeof(diff -> 'before') IN ('object', 'null') AND jsonb_typeof(diff -> 'after') IN ('object', 'null'))");
                    table.CheckConstraint("ck_audit_events_mcp_tool", "mcp_tool IS NULL OR (actor_type = 'agent' AND char_length(mcp_tool) BETWEEN 1 AND 100)");
                });

            migrationBuilder.CreateTable(
                name: "data_keys",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: true),
                    wrapped_key = table.Column<byte[]>(type: "bytea", nullable: false),
                    master_key_id = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    rewrapped_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_data_keys", x => x.id);
                    table.CheckConstraint("ck_data_keys_master_key_id", "master_key_id ~ '^[0-9a-f]{16}$'");
                    table.CheckConstraint("ck_data_keys_wrapped_key", "octet_length(wrapped_key) = 61");
                });

            migrationBuilder.CreateTable(
                name: "dead_events",
                schema: "core",
                columns: table => new
                {
                    consumer = table.Column<string>(type: "text", nullable: false),
                    event_id = table.Column<Guid>(type: "uuid", nullable: false),
                    position = table.Column<long>(type: "bigint", nullable: false),
                    type = table.Column<string>(type: "text", nullable: false),
                    resource = table.Column<string>(type: "text", nullable: true),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: true),
                    project_id = table.Column<Guid>(type: "uuid", nullable: true),
                    actor_type = table.Column<string>(type: "text", nullable: false),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: true),
                    payload = table.Column<string>(type: "jsonb", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    error = table.Column<string>(type: "text", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    failed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    call_run_id = table.Column<Guid>(type: "uuid", nullable: true),
                    call_depth = table.Column<short>(type: "smallint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dead_events", x => new { x.consumer, x.event_id });
                    table.CheckConstraint("ck_dead_events_actor", "actor_type IN ('system', 'anonymous') OR actor_id IS NOT NULL");
                    table.CheckConstraint("ck_dead_events_call", "(call_run_id IS NULL) = (call_depth IS NULL) AND (call_depth IS NULL OR (actor_type = 'function' AND call_depth BETWEEN 1 AND 10))");
                });

            migrationBuilder.CreateTable(
                name: "event_cursors",
                schema: "core",
                columns: table => new
                {
                    consumer = table.Column<string>(type: "text", nullable: false),
                    position = table.Column<long>(type: "bigint", nullable: false),
                    single_until = table.Column<long>(type: "bigint", nullable: true),
                    attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "text", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_event_cursors", x => x.consumer);
                });

            migrationBuilder.CreateTable(
                name: "event_log_state",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    last_position = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_event_log_state", x => x.id);
                    table.CheckConstraint("ck_event_log_state_one_row", "id");
                });

            migrationBuilder.CreateTable(
                name: "events",
                schema: "core",
                columns: table => new
                {
                    position = table.Column<long>(type: "bigint", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    type = table.Column<string>(type: "text", nullable: false),
                    resource = table.Column<string>(type: "text", nullable: true),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: true),
                    project_id = table.Column<Guid>(type: "uuid", nullable: true),
                    actor_type = table.Column<string>(type: "text", nullable: false),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: true),
                    payload = table.Column<string>(type: "jsonb", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    call_run_id = table.Column<Guid>(type: "uuid", nullable: true),
                    call_depth = table.Column<short>(type: "smallint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_events", x => x.position);
                    table.CheckConstraint("ck_events_actor", "actor_type IN ('system', 'anonymous') OR actor_id IS NOT NULL");
                    table.CheckConstraint("ck_events_call", "(call_run_id IS NULL) = (call_depth IS NULL) AND (call_depth IS NULL OR (actor_type = 'function' AND call_depth BETWEEN 1 AND 10))");
                });

            migrationBuilder.CreateTable(
                name: "idempotency_keys",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    scope = table.Column<byte[]>(type: "bytea", nullable: false),
                    key = table.Column<string>(type: "text", nullable: false),
                    request_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    claim_token = table.Column<Guid>(type: "uuid", nullable: false),
                    locked_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    response_status = table.Column<int>(type: "integer", nullable: true),
                    response_headers = table.Column<string>(type: "jsonb", nullable: true),
                    response_body = table.Column<byte[]>(type: "bytea", nullable: true),
                    body_withheld = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_idempotency_keys", x => x.id);
                    table.CheckConstraint("ck_idempotency_keys_state", "state IN ('started', 'committed', 'completed')");
                });

            migrationBuilder.CreateTable(
                name: "jobs",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    payload = table.Column<string>(type: "jsonb", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: true),
                    project_id = table.Column<Guid>(type: "uuid", nullable: true),
                    state = table.Column<string>(type: "text", nullable: false),
                    run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    locked_by = table.Column<Guid>(type: "uuid", nullable: true),
                    lock_token = table.Column<Guid>(type: "uuid", nullable: true),
                    locked_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    dedupe_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    last_error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    dead_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_jobs", x => x.id);
                    table.CheckConstraint("ck_jobs_dead", "(state = 'dead') = (dead_at IS NOT NULL)");
                    table.CheckConstraint("ck_jobs_lock", "(state = 'running') = (locked_by IS NOT NULL) AND (state = 'running') = (lock_token IS NOT NULL) AND (state = 'running') = (locked_until IS NOT NULL)");
                    table.CheckConstraint("ck_jobs_state", "state IN ('queued', 'running', 'dead')");
                });

            migrationBuilder.CreateTable(
                name: "outbox_events",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    seq = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    type = table.Column<string>(type: "text", nullable: false),
                    resource = table.Column<string>(type: "text", nullable: true),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: true),
                    project_id = table.Column<Guid>(type: "uuid", nullable: true),
                    actor_type = table.Column<string>(type: "text", nullable: false),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: true),
                    payload = table.Column<string>(type: "jsonb", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    call_run_id = table.Column<Guid>(type: "uuid", nullable: true),
                    call_depth = table.Column<short>(type: "smallint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_outbox_events", x => x.id);
                    table.CheckConstraint("ck_outbox_events_actor", "actor_type IN ('system', 'anonymous') OR actor_id IS NOT NULL");
                    table.CheckConstraint("ck_outbox_events_call", "(call_run_id IS NULL) = (call_depth IS NULL) AND (call_depth IS NULL OR (actor_type = 'function' AND call_depth BETWEEN 1 AND 10))");
                    table.CheckConstraint("ck_outbox_events_resource", "resource IS NULL OR resource ~ '^[a-z0-9_-]{1,63}(\\.[a-z0-9_-]{1,63})?$'");
                });

            migrationBuilder.CreateTable(
                name: "schedules",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    source = table.Column<string>(type: "text", nullable: false),
                    cron = table.Column<string>(type: "text", nullable: false),
                    time_zone = table.Column<string>(type: "text", nullable: false, defaultValue: "UTC"),
                    job_kind = table.Column<string>(type: "text", nullable: false),
                    payload = table.Column<string>(type: "jsonb", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: true),
                    project_id = table.Column<Guid>(type: "uuid", nullable: true),
                    enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    next_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_schedules", x => x.id);
                    table.CheckConstraint("ck_schedules_name", "char_length(name) BETWEEN 1 AND 200");
                    table.CheckConstraint("ck_schedules_source", "source IN ('code', 'data')");
                });

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_actor_id_occurred_at_id",
                schema: "core",
                table: "audit_events",
                columns: new[] { "actor_id", "occurred_at", "id" },
                descending: new[] { false, true, true },
                filter: "actor_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_actor_type_occurred_at_id",
                schema: "core",
                table: "audit_events",
                columns: new[] { "actor_type", "occurred_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_agent_project",
                schema: "core",
                table: "audit_events",
                columns: new[] { "project_id", "occurred_at", "id" },
                descending: new[] { false, true, true },
                filter: "actor_type = 'agent'");

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_occurred_at_id",
                schema: "core",
                table: "audit_events",
                columns: new[] { "occurred_at", "id" },
                descending: new bool[0]);

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_project_id_occurred_at_id",
                schema: "core",
                table: "audit_events",
                columns: new[] { "project_id", "occurred_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_request_id",
                schema: "core",
                table: "audit_events",
                column: "request_id",
                filter: "request_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_target_occurred_at_id",
                schema: "core",
                table: "audit_events",
                columns: new[] { "target_type", "target_id", "occurred_at", "id" },
                descending: new[] { false, false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_data_keys_master_key_id",
                schema: "core",
                table: "data_keys",
                column: "master_key_id");

            migrationBuilder.CreateIndex(
                name: "ux_data_keys_project_id",
                schema: "core",
                table: "data_keys",
                column: "project_id",
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_dead_events_failed_at",
                schema: "core",
                table: "dead_events",
                column: "failed_at");

            migrationBuilder.CreateIndex(
                name: "ux_events_id",
                schema: "core",
                table: "events",
                column: "id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_idempotency_keys_expires_at",
                schema: "core",
                table: "idempotency_keys",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "ix_idempotency_keys_scope_key",
                schema: "core",
                table: "idempotency_keys",
                columns: new[] { "scope", "key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_jobs_dead",
                schema: "core",
                table: "jobs",
                column: "dead_at",
                filter: "state = 'dead'");

            migrationBuilder.CreateIndex(
                name: "ix_jobs_ready",
                schema: "core",
                table: "jobs",
                columns: new[] { "kind", "run_at", "id" },
                filter: "state = 'queued'");

            migrationBuilder.CreateIndex(
                name: "ix_jobs_running",
                schema: "core",
                table: "jobs",
                column: "locked_until",
                filter: "state = 'running'");

            migrationBuilder.CreateIndex(
                name: "ux_jobs_dedupe_key",
                schema: "core",
                table: "jobs",
                column: "dedupe_key",
                unique: true,
                filter: "dedupe_key IS NOT NULL AND state <> 'dead'");

            migrationBuilder.CreateIndex(
                name: "ix_outbox_events_seq",
                schema: "core",
                table: "outbox_events",
                column: "seq",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_schedules_due",
                schema: "core",
                table: "schedules",
                column: "next_run_at",
                filter: "enabled AND next_run_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ux_schedules_name",
                schema: "core",
                table: "schedules",
                column: "name",
                unique: true);

            // Spec 0006, the dry run backstop: a transaction that wrote an outbox event during a dry run cannot commit.
            // The WHEN test runs at insert time, so a normal insert queues nothing; a rollback never reaches the trigger.
            migrationBuilder.Sql("""
                CREATE FUNCTION core.refuse_dry_run_commit() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                  RAISE EXCEPTION 'a dry run tried to commit' USING ERRCODE = 'OR002';
                END $$;

                CREATE CONSTRAINT TRIGGER outbox_events_dry_run_wall
                  AFTER INSERT ON core.outbox_events
                  DEFERRABLE INITIALLY DEFERRED
                  FOR EACH ROW
                  WHEN (current_setting('orvano.dry_run', true) = 'on')
                  EXECUTE FUNCTION core.refuse_dry_run_commit();
                """);

            // Spec 0008: the one state row, the relay, the storage settings and the dry run backstop on the queue.
            migrationBuilder.Sql("""
                INSERT INTO core.event_log_state (id, last_position) VALUES (true, 0);

                CREATE FUNCTION core.relay_outbox(p_limit integer, p_now timestamptz) RETURNS integer
                  LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
                DECLARE v_base bigint; v_count integer;
                BEGIN
                  IF NOT EXISTS (SELECT 1 FROM core.outbox_events) THEN
                    RETURN 0;
                  END IF;
                  SELECT last_position INTO v_base FROM core.event_log_state WHERE id FOR UPDATE;
                  WITH picked AS (
                    SELECT seq FROM core.outbox_events ORDER BY seq LIMIT p_limit
                  ), moved AS (
                    DELETE FROM core.outbox_events o USING picked p WHERE o.seq = p.seq
                    RETURNING o.seq, o.id, o.type, o.resource, o.organization_id, o.project_id, o.actor_type, o.actor_id, o.payload, o.occurred_at, o.call_run_id, o.call_depth
                  ), inserted AS (
                    INSERT INTO core.events (position, id, type, resource, organization_id, project_id, actor_type, actor_id, payload, occurred_at, recorded_at, call_run_id, call_depth)
                    SELECT v_base + row_number() OVER (ORDER BY seq), id, type, resource, organization_id, project_id, actor_type, actor_id, payload, occurred_at, p_now, call_run_id, call_depth
                    FROM moved
                    RETURNING 1
                  )
                  SELECT count(*) INTO v_count FROM inserted;
                  IF v_count > 0 THEN
                    UPDATE core.event_log_state SET last_position = v_base + v_count WHERE id;
                  END IF;
                  RETURN v_count;
                END $$;
                REVOKE ALL ON FUNCTION core.relay_outbox(integer, timestamptz) FROM PUBLIC;

                ALTER TABLE core.outbox_events SET (autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = 1000, autovacuum_analyze_scale_factor = 0, autovacuum_analyze_threshold = 1000);
                ALTER TABLE core.jobs SET (autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = 1000, autovacuum_analyze_scale_factor = 0, autovacuum_analyze_threshold = 1000, fillfactor = 70);
                ALTER TABLE core.event_cursors SET (fillfactor = 50);
                ALTER TABLE core.events SET (autovacuum_vacuum_scale_factor = 0.05);

                CREATE CONSTRAINT TRIGGER jobs_dry_run_wall
                  AFTER INSERT ON core.jobs
                  DEFERRABLE INITIALLY DEFERRED
                  FOR EACH ROW
                  WHEN (current_setting('orvano.dry_run', true) = 'on')
                  EXECUTE FUNCTION core.refuse_dry_run_commit();
                """);

            // Spec 0008: the log trim (never past a registered consumer's bookmark) and the dry run backstop on schedules.
            migrationBuilder.Sql("""
                CREATE FUNCTION core.trim_events(p_before timestamptz, p_consumers text[], p_limit integer) RETURNS integer
                  LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog AS $$
                  WITH gone AS (
                    DELETE FROM core.events e
                    USING (SELECT position FROM core.events ORDER BY position LIMIT p_limit) old
                    WHERE e.position = old.position
                      AND e.recorded_at < p_before
                      AND e.position <= COALESCE((SELECT min(position) FROM core.event_cursors WHERE consumer = ANY(p_consumers)), 9223372036854775807)
                    RETURNING 1
                  )
                  SELECT count(*)::integer FROM gone;
                $$;
                REVOKE ALL ON FUNCTION core.trim_events(timestamptz, text[], integer) FROM PUBLIC;

                CREATE CONSTRAINT TRIGGER schedules_dry_run_wall
                  AFTER INSERT OR UPDATE ON core.schedules
                  DEFERRABLE INITIALLY DEFERRED
                  FOR EACH ROW
                  WHEN (current_setting('orvano.dry_run', true) = 'on')
                  EXECUTE FUNCTION core.refuse_dry_run_commit();
                """);

            // Spec 0009, Delete: the dry run backstop of spec 0006 for this table. A transaction that changed a data key
            // during a dry run (orvano.dry_run set by DeleteProjectKeyAsync) cannot commit; a rollback never reaches it.
            migrationBuilder.Sql("""
                CREATE CONSTRAINT TRIGGER data_keys_dry_run_wall
                  AFTER INSERT OR UPDATE OR DELETE ON core.data_keys
                  DEFERRABLE INITIALLY DEFERRED
                  FOR EACH ROW
                  WHEN (current_setting('orvano.dry_run', true) = 'on')
                  EXECUTE FUNCTION core.refuse_dry_run_commit();
                """);

            // Spec 0014: the audit log is append only. The guard refuses every update and truncate, and every delete except
            // one made with the trim gate on a row older than 90 days (the floor uses the database clock, which now() fixes
            // for the whole transaction). The action index uses the "C" collation so an action family is a range scan.
            migrationBuilder.Sql("""
                CREATE FUNCTION core.guard_audit_events() RETURNS trigger
                  LANGUAGE plpgsql SET search_path = pg_catalog, pg_temp AS $$
                BEGIN
                  IF TG_OP = 'DELETE' THEN
                    IF current_setting('orvano.audit_trim', true) = 'on'
                       AND OLD.occurred_at < now() - interval '90 days' THEN
                      RETURN OLD;
                    END IF;
                  END IF;
                  RAISE EXCEPTION 'core.audit_events is append only'
                    USING ERRCODE = '23001',
                          HINT = 'Audit rows are never changed. Old rows leave only through core.trim_audit_events.';
                END $$;

                CREATE TRIGGER audit_events_no_update BEFORE UPDATE ON core.audit_events
                  FOR EACH ROW EXECUTE FUNCTION core.guard_audit_events();
                CREATE TRIGGER audit_events_guard_delete BEFORE DELETE ON core.audit_events
                  FOR EACH ROW EXECUTE FUNCTION core.guard_audit_events();
                CREATE TRIGGER audit_events_no_truncate BEFORE TRUNCATE ON core.audit_events
                  FOR EACH STATEMENT EXECUTE FUNCTION core.guard_audit_events();

                CREATE INDEX ix_audit_events_action_occurred_at_id
                  ON core.audit_events (action COLLATE "C", occurred_at DESC, id DESC);
                """);

            // Spec 0014, retention: the only way rows leave. The gate is local to the transaction and only this function
            // turns it on; LEAST keeps the 90 day floor whatever cutoff the caller passes.
            migrationBuilder.Sql("""
                CREATE FUNCTION core.trim_audit_events(p_before timestamptz, p_limit integer) RETURNS integer
                  LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
                DECLARE removed integer;
                BEGIN
                  PERFORM set_config('orvano.audit_trim', 'on', true);
                  WITH expired AS (
                    SELECT id FROM core.audit_events
                    WHERE occurred_at < LEAST(p_before, now() - interval '90 days')
                    ORDER BY occurred_at, id
                    LIMIT p_limit
                  ), gone AS (
                    DELETE FROM core.audit_events a USING expired e WHERE a.id = e.id RETURNING 1
                  )
                  SELECT count(*)::integer INTO removed FROM gone;
                  PERFORM set_config('orvano.audit_trim', 'off', true);
                  RETURN removed;
                END $$;
                REVOKE ALL ON FUNCTION core.trim_audit_events(timestamptz, integer) FROM PUBLIC;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "audit_events",
                schema: "core");

            migrationBuilder.DropTable(
                name: "data_keys",
                schema: "core");

            migrationBuilder.DropTable(
                name: "dead_events",
                schema: "core");

            migrationBuilder.DropTable(
                name: "event_cursors",
                schema: "core");

            migrationBuilder.DropTable(
                name: "event_log_state",
                schema: "core");

            migrationBuilder.DropTable(
                name: "events",
                schema: "core");

            migrationBuilder.DropTable(
                name: "idempotency_keys",
                schema: "core");

            migrationBuilder.DropTable(
                name: "jobs",
                schema: "core");

            migrationBuilder.DropTable(
                name: "outbox_events",
                schema: "core");

            migrationBuilder.DropTable(
                name: "schedules",
                schema: "core");

            migrationBuilder.Sql("""
                DROP FUNCTION core.trim_audit_events(timestamptz, integer);
                DROP FUNCTION core.guard_audit_events();
                DROP FUNCTION core.trim_events(timestamptz, text[], integer);
                DROP FUNCTION core.relay_outbox(integer, timestamptz);
                DROP FUNCTION core.refuse_dry_run_commit();
                DROP FUNCTION core.typeid(text, uuid);
                DROP FUNCTION core.current_project_id();
                """);
        }
    }
}
