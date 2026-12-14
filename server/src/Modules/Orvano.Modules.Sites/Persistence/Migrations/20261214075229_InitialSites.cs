using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Orvano.Infrastructure.Database;

#nullable disable

namespace Orvano.Modules.Sites.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InitialSites : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "sites");

            migrationBuilder.CreateTable(
                name: "sites",
                schema: "sites",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    production_deployment_id = table.Column<Guid>(type: "uuid", nullable: true),
                    previous_production_deployment_id = table.Column<Guid>(type: "uuid", nullable: true),
                    env_production = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                    env_preview = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sites", x => x.id);
                    table.CheckConstraint("ck_sites_env", "jsonb_typeof(env_production) = 'object' AND jsonb_typeof(env_preview) = 'object'");
                    table.CheckConstraint("ck_sites_name", "name ~ '^[a-z0-9]([a-z0-9-]{0,28}[a-z0-9])?$' AND position('--' in name) = 0");
                });

            migrationBuilder.CreateTable(
                name: "blobs",
                schema: "sites",
                columns: table => new
                {
                    site_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sha256 = table.Column<byte[]>(type: "bytea", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    size = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_blobs", x => new { x.site_id, x.sha256 });
                    table.CheckConstraint("ck_blobs_sha256", "octet_length(sha256) = 32");
                    table.CheckConstraint("ck_blobs_size", "size >= 0");
                    table.ForeignKey(
                        name: "fk_blobs_sites_site_id",
                        column: x => x.site_id,
                        principalSchema: "sites",
                        principalTable: "sites",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "deployments",
                schema: "sites",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    site_id = table.Column<Guid>(type: "uuid", nullable: false),
                    archive_format = table.Column<string>(type: "text", nullable: false),
                    file_count = table.Column<int>(type: "integer", nullable: false),
                    total_bytes = table.Column<long>(type: "bigint", nullable: false),
                    fallback = table.Column<string>(type: "text", nullable: true),
                    actor_type = table.Column<string>(type: "text", nullable: false),
                    actor_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_deployments", x => x.id);
                    table.CheckConstraint("ck_deployments_archive_format", "archive_format IN ('zip', 'tar_gz')");
                    table.CheckConstraint("ck_deployments_file_count", "file_count >= 1 AND total_bytes >= 0");
                    table.ForeignKey(
                        name: "fk_deployments_sites_site_id",
                        column: x => x.site_id,
                        principalSchema: "sites",
                        principalTable: "sites",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "deployment_files",
                schema: "sites",
                columns: table => new
                {
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    path = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    sha256 = table.Column<byte[]>(type: "bytea", nullable: false),
                    size = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_deployment_files", x => new { x.deployment_id, x.path });
                    table.CheckConstraint("ck_deployment_files_sha256", "octet_length(sha256) = 32");
                    table.CheckConstraint("ck_deployment_files_size", "size >= 0");
                    table.ForeignKey(
                        name: "fk_deployment_files_deployments_deployment_id",
                        column: x => x.deployment_id,
                        principalSchema: "sites",
                        principalTable: "deployments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_blobs_project_id",
                schema: "sites",
                table: "blobs",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_deployment_files_project_id",
                schema: "sites",
                table: "deployment_files",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_deployments_project_id",
                schema: "sites",
                table: "deployments",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_deployments_site_id_created_at",
                schema: "sites",
                table: "deployments",
                columns: new[] { "site_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ux_deployments_site_id_id",
                schema: "sites",
                table: "deployments",
                columns: new[] { "site_id", "id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_sites_project_id",
                schema: "sites",
                table: "sites",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ux_sites_name",
                schema: "sites",
                table: "sites",
                column: "name",
                unique: true);

            // Spec 0076: every table sits behind the project wall; the project_id indexes serve it.
            migrationBuilder.EnableProjectWall("sites", "sites");
            migrationBuilder.EnableProjectWall("sites", "deployments");
            migrationBuilder.EnableProjectWall("sites", "deployment_files");
            migrationBuilder.EnableProjectWall("sites", "blobs");

            // Spec 0076, AC-8: a pointer names one of the site's own deployments, never another site's.
            migrationBuilder.Sql("""
                ALTER TABLE sites.sites
                  ADD CONSTRAINT fk_sites_production_deployment FOREIGN KEY (id, production_deployment_id) REFERENCES sites.deployments (site_id, id),
                  ADD CONSTRAINT fk_sites_previous_production_deployment FOREIGN KEY (id, previous_production_deployment_id) REFERENCES sites.deployments (site_id, id);
                """);

            // Spec 0076, AC-10: the host branch's one read across projects, by site name and an optional deployment. Runs as
            // its owner, which passes the wall; only the app login may run it. The production address (no deployment) gets the
            // production deployment and env_production; a preview address its own deployment of this site and env_preview.
            migrationBuilder.Sql("""
                CREATE FUNCTION sites.find_route(p_name text, p_deployment uuid)
                  RETURNS TABLE (project_id uuid, site_id uuid, deployment_id uuid, fallback text, env jsonb)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT s.project_id, s.id, d.id, d.fallback,
                         CASE WHEN p_deployment IS NULL THEN s.env_production ELSE s.env_preview END
                  FROM sites.sites s
                  JOIN sites.deployments d ON d.site_id = s.id AND d.id = coalesce(p_deployment, s.production_deployment_id)
                  WHERE s.name = p_name
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION sites.find_route(text, uuid) FROM PUBLIC;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION sites.find_route(text, uuid);");
            migrationBuilder.Sql("ALTER TABLE sites.sites DROP CONSTRAINT fk_sites_production_deployment, DROP CONSTRAINT fk_sites_previous_production_deployment;");

            migrationBuilder.DropTable(
                name: "blobs",
                schema: "sites");

            migrationBuilder.DropTable(
                name: "deployment_files",
                schema: "sites");

            migrationBuilder.DropTable(
                name: "deployments",
                schema: "sites");

            migrationBuilder.DropTable(
                name: "sites",
                schema: "sites");
        }
    }
}
