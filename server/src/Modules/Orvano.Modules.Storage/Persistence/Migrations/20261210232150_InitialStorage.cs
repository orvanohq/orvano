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
                name: "store_identity",
                schema: "storage",
                columns: table => new
                {
                    singleton = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_store_identity", x => x.singleton);
                    table.CheckConstraint("ck_store_identity_singleton", "singleton");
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

            migrationBuilder.CreateTable(
                name: "uploads",
                schema: "storage",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    bucket_id = table.Column<Guid>(type: "uuid", nullable: false),
                    creator_type = table.Column<string>(type: "text", nullable: false),
                    creator_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    declared_type = table.Column<string>(type: "text", nullable: true),
                    owner_id = table.Column<Guid>(type: "uuid", nullable: true),
                    metadata = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                    length = table.Column<long>(type: "bigint", nullable: false),
                    received = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    state = table.Column<string>(type: "text", nullable: false),
                    file_id = table.Column<Guid>(type: "uuid", nullable: true),
                    lease_id = table.Column<Guid>(type: "uuid", nullable: true),
                    lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_uploads", x => x.id);
                    table.CheckConstraint("ck_uploads_creator_type", "creator_type IN ('user', 'api_key', 'agent', 'account', 'function')");
                    table.CheckConstraint("ck_uploads_file_id", "(state = 'finished') = (file_id IS NOT NULL)");
                    table.CheckConstraint("ck_uploads_length", "length >= 0");
                    table.CheckConstraint("ck_uploads_metadata", "jsonb_typeof(metadata) = 'object'");
                    table.CheckConstraint("ck_uploads_name", "octet_length(name) BETWEEN 1 AND 1024");
                    table.CheckConstraint("ck_uploads_received", "received >= 0 AND received <= length");
                    table.CheckConstraint("ck_uploads_state", "state IN ('receiving', 'finished')");
                    table.ForeignKey(
                        name: "fk_uploads_buckets_bucket_id",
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

            migrationBuilder.CreateIndex(
                name: "ix_uploads_bucket_id",
                schema: "storage",
                table: "uploads",
                column: "bucket_id");

            migrationBuilder.CreateIndex(
                name: "ix_uploads_expires_at",
                schema: "storage",
                table: "uploads",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "ix_uploads_project_id",
                schema: "storage",
                table: "uploads",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_uploads_receiving_creator",
                schema: "storage",
                table: "uploads",
                columns: new[] { "project_id", "creator_type", "creator_id" },
                filter: "state = 'receiving'");

            // Spec 0041: both tables sit behind the project wall; their leading project_id indexes serve it. Spec 0045 adds
            // the resumable uploads, walled the same way.
            migrationBuilder.EnableProjectWall("storage", "buckets");
            migrationBuilder.EnableProjectWall("storage", "files");
            migrationBuilder.EnableProjectWall("storage", "uploads");

            // Spec 0047: store_identity is instance wide (no project_id, so no wall); the app login may only read and
            // insert it (appendOnlyTables). recent_blobs is the startup sample check's one read across projects: IDs
            // only, at most 20 rows, granted to the app login through functions.
            migrationBuilder.Sql("""
                CREATE FUNCTION storage.recent_blobs(max_rows integer)
                  RETURNS TABLE (project_id uuid, bucket_id uuid, blob_id uuid)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT f.project_id, f.bucket_id, f.blob_id
                  FROM storage.files f
                  ORDER BY f.created_at DESC, f.id DESC
                  LIMIT least(max_rows, 20)
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION storage.recent_blobs(integer) FROM PUBLIC;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION storage.recent_blobs(integer);");

            migrationBuilder.DropTable(
                name: "files",
                schema: "storage");

            migrationBuilder.DropTable(
                name: "store_identity",
                schema: "storage");

            migrationBuilder.DropTable(
                name: "uploads",
                schema: "storage");

            migrationBuilder.DropTable(
                name: "buckets",
                schema: "storage");
        }
    }
}
