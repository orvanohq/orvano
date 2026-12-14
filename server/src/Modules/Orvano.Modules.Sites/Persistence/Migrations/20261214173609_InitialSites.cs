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
                name: "domains",
                schema: "sites",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    domain = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    verification_token = table.Column<string>(type: "text", nullable: false),
                    site_id = table.Column<Guid>(type: "uuid", nullable: true),
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: true),
                    function_id = table.Column<Guid>(type: "uuid", nullable: true),
                    pending_since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    verified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    checked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    failing_since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    next_check_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    check_result = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_domains", x => x.id);
                    table.CheckConstraint("ck_domains_check_result", "check_result IS NULL OR check_result IN ('verified', 'record_missing', 'dns_error', 'held_elsewhere')");
                    table.CheckConstraint("ck_domains_domain", "length(domain) BETWEEN 3 AND 253 AND domain ~ '^[a-z0-9.-]+$'");
                    table.CheckConstraint("ck_domains_status", "status IN ('pending', 'verified')");
                    table.CheckConstraint("ck_domains_target", "(deployment_id IS NULL OR site_id IS NOT NULL) AND (site_id IS NULL OR function_id IS NULL)");
                    table.CheckConstraint("ck_domains_token", "length(verification_token) = 32");
                    table.ForeignKey(
                        name: "fk_domains_sites_site_id",
                        column: x => x.site_id,
                        principalSchema: "sites",
                        principalTable: "sites",
                        principalColumn: "id");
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
                name: "ix_domains_site_id",
                schema: "sites",
                table: "domains",
                column: "site_id");

            migrationBuilder.CreateIndex(
                name: "ix_domains_status_next_check_at",
                schema: "sites",
                table: "domains",
                columns: new[] { "status", "next_check_at" });

            migrationBuilder.CreateIndex(
                name: "ux_domains_project_domain",
                schema: "sites",
                table: "domains",
                columns: new[] { "project_id", "domain" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_domains_verified",
                schema: "sites",
                table: "domains",
                column: "domain",
                unique: true,
                filter: "status = 'verified'");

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
            migrationBuilder.EnableProjectWall("sites", "domains");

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

            // Spec 0083, AC-2 and AC-12: a pinned deployment is one of the domain's own site's deployments. NO ACTION, like the
            // site key: every path that deletes a site detaches its domains first, so a forgotten path fails loudly.
            migrationBuilder.Sql("""
                ALTER TABLE sites.domains
                  ADD CONSTRAINT fk_domains_site_deployment FOREIGN KEY (site_id, deployment_id) REFERENCES sites.deployments (site_id, id);
                """);

            // Spec 0083, AC-8: the custom domain host set, read by every process every few seconds. Every row with its site's
            // name, never the verification token; verified rows first, so a capped read keeps the ones that route.
            migrationBuilder.Sql("""
                CREATE FUNCTION sites.domain_routes(p_limit integer)
                  RETURNS TABLE (domain text, project_id uuid, id uuid, status text, site_name text, deployment_id uuid, function_id uuid)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT d.domain, d.project_id, d.id, d.status, s.name, d.deployment_id, d.function_id
                  FROM sites.domains d
                  LEFT JOIN sites.sites s ON s.id = d.site_id
                  ORDER BY d.status = 'verified' DESC, d.domain, d.id
                  LIMIT p_limit
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION sites.domain_routes(integer) FROM PUBLIC;");

            // Spec 0083, AC-6: the rows the check job takes, across projects: verified rows first, then pending, each oldest due first.
            migrationBuilder.Sql("""
                CREATE FUNCTION sites.due_domains(p_limit integer)
                  RETURNS TABLE (id uuid, project_id uuid)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  (SELECT d.id, d.project_id FROM sites.domains d
                    WHERE d.status = 'verified' AND d.next_check_at <= now() ORDER BY d.next_check_at, d.id LIMIT p_limit)
                  UNION ALL
                  (SELECT d.id, d.project_id FROM sites.domains d
                    WHERE d.status = 'pending' AND d.next_check_at <= now() ORDER BY d.next_check_at, d.id LIMIT p_limit)
                  LIMIT p_limit
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION sites.due_domains(integer) FROM PUBLIC;");

            // Spec 0083, AC-5: the one verified holder of a name, across projects; never its token.
            migrationBuilder.Sql("""
                CREATE FUNCTION sites.holder_of(p_domain text)
                  RETURNS TABLE (id uuid, project_id uuid)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT d.id, d.project_id FROM sites.domains d WHERE d.domain = p_domain AND d.status = 'verified'
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION sites.holder_of(text) FROM PUBLIC;");

            // Spec 0083, AC-6: a released name's claimant is checked at the next run, in its own project.
            migrationBuilder.Sql("""
                CREATE FUNCTION sites.make_due(p_domain_id uuid)
                  RETURNS void
                  LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  UPDATE sites.domains SET next_check_at = now() WHERE id = p_domain_id AND status = 'pending'
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION sites.make_due(uuid) FROM PUBLIC;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION sites.make_due(uuid);");
            migrationBuilder.Sql("DROP FUNCTION sites.holder_of(text);");
            migrationBuilder.Sql("DROP FUNCTION sites.due_domains(integer);");
            migrationBuilder.Sql("DROP FUNCTION sites.domain_routes(integer);");
            migrationBuilder.Sql("ALTER TABLE sites.domains DROP CONSTRAINT fk_domains_site_deployment;");
            migrationBuilder.Sql("DROP FUNCTION sites.find_route(text, uuid);");
            migrationBuilder.Sql("ALTER TABLE sites.sites DROP CONSTRAINT fk_sites_production_deployment, DROP CONSTRAINT fk_sites_previous_production_deployment;");

            migrationBuilder.DropTable(
                name: "blobs",
                schema: "sites");

            migrationBuilder.DropTable(
                name: "deployment_files",
                schema: "sites");

            migrationBuilder.DropTable(
                name: "domains",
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
