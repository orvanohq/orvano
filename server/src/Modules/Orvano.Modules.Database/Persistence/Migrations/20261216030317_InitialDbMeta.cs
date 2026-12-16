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
                name: "databases",
                schema: "db_meta",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    type = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by_type = table.Column<string>(type: "text", nullable: false),
                    created_by_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_databases", x => x.id);
                    table.CheckConstraint("ck_databases_name", "name ~ '^[a-z][a-z0-9_]{0,31}$' AND name !~ '^(orvano_|pg_)' AND name NOT IN ('default', 'databases', 'backups', 'restores', 'tables', 'migrations', 'schema', 'transactions', 'types', 'sql')");
                    table.CheckConstraint("ck_databases_not_default", "id <> project_id");
                    table.CheckConstraint("ck_databases_type", "type IN ('postgres')");
                });

            migrationBuilder.CreateTable(
                name: "migrations",
                schema: "db_meta",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    database_id = table.Column<Guid>(type: "uuid", nullable: false),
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
                    database_id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    document = table.Column<string>(type: "json", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_schemas", x => x.database_id);
                    table.CheckConstraint("ck_schemas_version", "version >= 0");
                });

            migrationBuilder.CreateIndex(
                name: "ux_databases_project_id_name",
                schema: "db_meta",
                table: "databases",
                columns: new[] { "project_id", "name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_migrations_expires_at_planned",
                schema: "db_meta",
                table: "migrations",
                column: "expires_at",
                filter: "status = 'planned'");

            migrationBuilder.CreateIndex(
                name: "ix_migrations_project_id_database_id_created_at_id",
                schema: "db_meta",
                table: "migrations",
                columns: new[] { "project_id", "database_id", "created_at", "id" },
                descending: new[] { false, false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_migrations_project_id_database_id_planned",
                schema: "db_meta",
                table: "migrations",
                columns: new[] { "project_id", "database_id" },
                filter: "status = 'planned'");

            migrationBuilder.CreateIndex(
                name: "ix_schemas_project_id",
                schema: "db_meta",
                table: "schemas",
                column: "project_id");

            // Spec 0028 and spec 0094: a database, a schema document and a migration belong to one project, so all three
            // tables take the project wall. Each has an index that leads with project_id (the database name index, the
            // schemas project index and the history index).
            migrationBuilder.EnableProjectWall("db_meta", "databases");
            migrationBuilder.EnableProjectWall("db_meta", "schemas");
            migrationBuilder.EnableProjectWall("db_meta", "migrations");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "databases",
                schema: "db_meta");

            migrationBuilder.DropTable(
                name: "migrations",
                schema: "db_meta");

            migrationBuilder.DropTable(
                name: "schemas",
                schema: "db_meta");
        }
    }
}
