using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Orvano.Infrastructure.Database;

#nullable disable

namespace Orvano.Modules.Realtime.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InitialRealtime : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "realtime");

            migrationBuilder.CreateTable(
                name: "room_rules",
                schema: "realtime",
                columns: table => new
                {
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    prefix = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    join = table.Column<string[]>(type: "text[]", nullable: false),
                    send = table.Column<string[]>(type: "text[]", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_room_rules", x => new { x.project_id, x.prefix });
                    table.CheckConstraint("ck_room_rules_join", "cardinality(\"join\") <= 50");
                    table.CheckConstraint("ck_room_rules_prefix", "prefix = '*' OR (char_length(prefix) <= 128 AND prefix ~ '^[A-Za-z0-9_-]{1,64}(\\.[A-Za-z0-9_-]{1,64}){0,7}$')");
                    table.CheckConstraint("ck_room_rules_send", "cardinality(send) <= 50");
                });

            // Spec 0044: room rules sit behind the project wall; the primary key leads with project_id and serves it.
            migrationBuilder.EnableProjectWall("realtime", "room_rules");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "room_rules",
                schema: "realtime");
        }
    }
}
