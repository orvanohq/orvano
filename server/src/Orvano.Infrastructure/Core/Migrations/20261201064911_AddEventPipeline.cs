using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Orvano.Infrastructure.Core.Migrations
{
    /// <inheritdoc />
    internal partial class AddEventPipeline : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "resource",
                schema: "core",
                table: "outbox_events",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "seq",
                schema: "core",
                table: "outbox_events",
                type: "bigint",
                nullable: false)
                .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn);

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
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_events", x => x.position);
                    table.CheckConstraint("ck_events_actor", "actor_type = 'system' OR actor_id IS NOT NULL");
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

            migrationBuilder.CreateIndex(
                name: "ix_outbox_events_seq",
                schema: "core",
                table: "outbox_events",
                column: "seq",
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_outbox_events_resource",
                schema: "core",
                table: "outbox_events",
                sql: "resource IS NULL OR resource ~ '^[a-z0-9_-]{1,63}$'");

            migrationBuilder.CreateIndex(
                name: "ux_events_id",
                schema: "core",
                table: "events",
                column: "id",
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
                    RETURNING o.seq, o.id, o.type, o.resource, o.organization_id, o.project_id, o.actor_type, o.actor_id, o.payload, o.occurred_at
                  ), inserted AS (
                    INSERT INTO core.events (position, id, type, resource, organization_id, project_id, actor_type, actor_id, payload, occurred_at, recorded_at)
                    SELECT v_base + row_number() OVER (ORDER BY seq), id, type, resource, organization_id, project_id, actor_type, actor_id, payload, occurred_at, p_now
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
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER jobs_dry_run_wall ON core.jobs;
                DROP FUNCTION core.relay_outbox(integer, timestamptz);
                ALTER TABLE core.outbox_events RESET (autovacuum_vacuum_scale_factor, autovacuum_vacuum_threshold, autovacuum_analyze_scale_factor, autovacuum_analyze_threshold);
                """);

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
                name: "jobs",
                schema: "core");

            migrationBuilder.DropIndex(
                name: "ix_outbox_events_seq",
                schema: "core",
                table: "outbox_events");

            migrationBuilder.DropCheckConstraint(
                name: "ck_outbox_events_resource",
                schema: "core",
                table: "outbox_events");

            migrationBuilder.DropColumn(
                name: "resource",
                schema: "core",
                table: "outbox_events");

            migrationBuilder.DropColumn(
                name: "seq",
                schema: "core",
                table: "outbox_events");
        }
    }
}
