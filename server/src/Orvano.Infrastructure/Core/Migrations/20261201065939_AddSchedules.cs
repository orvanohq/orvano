using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orvano.Infrastructure.Core.Migrations
{
    /// <inheritdoc />
    internal partial class AddSchedules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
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
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER schedules_dry_run_wall ON core.schedules;
                DROP FUNCTION core.trim_events(timestamptz, text[], integer);
                """);

            migrationBuilder.DropTable(
                name: "schedules",
                schema: "core");
        }
    }
}
