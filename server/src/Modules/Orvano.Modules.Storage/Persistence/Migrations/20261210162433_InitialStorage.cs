using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Orvano.Infrastructure.Database;

#nullable disable

namespace Orvano.Modules.Storage.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InitialStorage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "storage");

            migrationBuilder.CreateTable(
                name: "buckets",
                schema: "storage",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    max_file_size = table.Column<long>(type: "bigint", nullable: false),
                    allowed_mime_types = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'"),
                    @public = table.Column<bool>(name: "public", type: "boolean", nullable: false, defaultValue: false),
                    rules_read = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'"),
                    rules_create = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'"),
                    rules_update = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'"),
                    rules_delete = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_buckets", x => x.id);
                    table.CheckConstraint("ck_buckets_allowed_mime_types", "cardinality(allowed_mime_types) <= 100");
                    table.CheckConstraint("ck_buckets_max_file_size", "max_file_size > 0");
                    table.CheckConstraint("ck_buckets_name", "name ~ '^[a-z0-9][a-z0-9_-]{0,62}$'");
                    table.CheckConstraint("ck_buckets_rules", "cardinality(rules_read) <= 50 AND cardinality(rules_create) <= 50 AND cardinality(rules_update) <= 50 AND cardinality(rules_delete) <= 50");
                });

            migrationBuilder.CreateTable(
                name: "files",
                schema: "storage",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    bucket_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    size = table.Column<long>(type: "bigint", nullable: false),
                    mime_type = table.Column<string>(type: "text", nullable: false),
                    sha256 = table.Column<byte[]>(type: "bytea", nullable: false),
                    owner_id = table.Column<Guid>(type: "uuid", nullable: true),
                    metadata = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                    blob_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_files", x => x.id);
                    table.CheckConstraint("ck_files_metadata", "jsonb_typeof(metadata) = 'object'");
                    table.CheckConstraint("ck_files_name", "octet_length(name) BETWEEN 1 AND 1024");
                    table.CheckConstraint("ck_files_sha256", "octet_length(sha256) = 32");
                    table.CheckConstraint("ck_files_size", "size >= 0");
                    table.ForeignKey(
                        name: "fk_files_buckets_bucket_id",
                        column: x => x.bucket_id,
                        principalSchema: "storage",
                        principalTable: "buckets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ux_buckets_project_id_name",
                schema: "storage",
                table: "buckets",
                columns: new[] { "project_id", "name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_files_bucket_id_owner_id_name_id",
                schema: "storage",
                table: "files",
                columns: new[] { "bucket_id", "owner_id", "name", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_files_project_id_bucket_id_name_id",
                schema: "storage",
                table: "files",
                columns: new[] { "project_id", "bucket_id", "name", "id" });

            migrationBuilder.CreateIndex(
                name: "ux_files_blob_id",
                schema: "storage",
                table: "files",
                column: "blob_id",
                unique: true);

            // Spec 0041: both tables sit behind the project wall; their leading project_id indexes serve it.
            migrationBuilder.EnableProjectWall("storage", "buckets");
            migrationBuilder.EnableProjectWall("storage", "files");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "files",
                schema: "storage");

            migrationBuilder.DropTable(
                name: "buckets",
                schema: "storage");
        }
    }
}
