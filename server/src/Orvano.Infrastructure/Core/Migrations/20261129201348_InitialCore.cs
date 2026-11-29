using System;
using System.Net;
using Microsoft.EntityFrameworkCore.Migrations;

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
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_audit_events", x => x.id);
                    table.CheckConstraint("ck_audit_events_actor", "actor_type = 'system' OR actor_id IS NOT NULL");
                });

            migrationBuilder.CreateTable(
                name: "outbox_events",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    type = table.Column<string>(type: "text", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: true),
                    project_id = table.Column<Guid>(type: "uuid", nullable: true),
                    actor_type = table.Column<string>(type: "text", nullable: false),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: true),
                    payload = table.Column<string>(type: "jsonb", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_outbox_events", x => x.id);
                    table.CheckConstraint("ck_outbox_events_actor", "actor_type = 'system' OR actor_id IS NOT NULL");
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION core.typeid(text, uuid);");
            migrationBuilder.Sql("DROP FUNCTION core.current_project_id();");

            migrationBuilder.DropTable(
                name: "audit_events",
                schema: "core");

            migrationBuilder.DropTable(
                name: "outbox_events",
                schema: "core");
        }
    }
}
