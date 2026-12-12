using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Orvano.Infrastructure.Database;

#nullable disable

namespace Orvano.Modules.Database.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InitialDbMeta : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "db_meta");

            migrationBuilder.CreateTable(
                name: "migrations",
                schema: "db_meta",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    description = table.Column<string>(type: "text", nullable: true),
                    operations = table.Column<string>(type: "json", nullable: false),
                    statements = table.Column<string[]>(type: "text[]", nullable: false),
                    warnings = table.Column<string>(type: "json", nullable: false),
                    confirm = table.Column<string[]>(type: "text[]", nullable: false),
                    tables = table.Column<string[]>(type: "text[]", nullable: false),
                    base_version = table.Column<int>(type: "integer", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: true),
                    planned_by_type = table.Column<string>(type: "text", nullable: false),
                    planned_by_id = table.Column<Guid>(type: "uuid", nullable: true),
                    planned_by_name = table.Column<string>(type: "text", nullable: true),
                    applied_by_type = table.Column<string>(type: "text", nullable: true),
                    applied_by_id = table.Column<Guid>(type: "uuid", nullable: true),
                    applied_by_name = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    applied_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    approval_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_migrations", x => x.id);
                    table.CheckConstraint("ck_migrations_applied", "(status = 'applied') = (version IS NOT NULL AND applied_at IS NOT NULL AND applied_by_type IS NOT NULL)");
                    table.CheckConstraint("ck_migrations_approval", "approval_id IS NULL OR status = 'applied'");
                    table.CheckConstraint("ck_migrations_base_version", "base_version >= 0");
                    table.CheckConstraint("ck_migrations_description", "description IS NULL OR char_length(description) BETWEEN 1 AND 200");
                    table.CheckConstraint("ck_migrations_status", "status IN ('planned', 'applied')");
                    table.CheckConstraint("ck_migrations_version", "version IS NULL OR version = base_version + 1");
                });

            migrationBuilder.CreateTable(
                name: "schemas",
                schema: "db_meta",
                columns: table => new
                {
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    document = table.Column<string>(type: "json", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_schemas", x => x.project_id);
                    table.CheckConstraint("ck_schemas_version", "version >= 0");
                });

            migrationBuilder.CreateIndex(
                name: "ix_migrations_expires_at_planned",
                schema: "db_meta",
                table: "migrations",
                column: "expires_at",
                filter: "status = 'planned'");

            migrationBuilder.CreateIndex(
                name: "ix_migrations_project_id_created_at_id",
                schema: "db_meta",
                table: "migrations",
                columns: new[] { "project_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_migrations_project_id_planned",
                schema: "db_meta",
                table: "migrations",
                column: "project_id",
                filter: "status = 'planned'");

            // Spec 0028: a schema document and a migration belong to one project, so both tables take the project wall.
            // Each has an index that leads with project_id (the schemas primary key, and the history index).
            migrationBuilder.EnableProjectWall("db_meta", "schemas");
            migrationBuilder.EnableProjectWall("db_meta", "migrations");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "migrations",
                schema: "db_meta");

            migrationBuilder.DropTable(
                name: "schemas",
                schema: "db_meta");
        }
    }
}
