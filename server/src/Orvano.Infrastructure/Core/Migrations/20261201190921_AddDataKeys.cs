using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orvano.Infrastructure.Core.Migrations
{
    /// <inheritdoc />
    internal partial class AddDataKeys : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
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
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "data_keys",
                schema: "core");
        }
    }
}
