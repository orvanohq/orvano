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
                    framework = table.Column<string>(type: "text", nullable: false, defaultValue: "static"),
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
                    table.CheckConstraint("ck_sites_framework", "framework IN ('static', 'nextjs')");
                    table.CheckConstraint("ck_sites_name", "name ~ '^[a-z0-9]([a-z0-9-]{0,28}[a-z0-9])?$' AND position('--' in name) = 0");
                });

            migrationBuilder.CreateTable(
                name: "aliases",
                schema: "sites",
                columns: table => new
                {
                    site_id = table.Column<Guid>(type: "uuid", nullable: false),
                    label = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    branch = table.Column<string>(type: "text", nullable: false),
                    pull_request = table.Column<int>(type: "integer", nullable: true),
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: true),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    event_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    installation_id = table.Column<long>(type: "bigint", nullable: true),
                    repository = table.Column<string>(type: "text", nullable: true),
                    comment_id = table.Column<long>(type: "bigint", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_aliases", x => new { x.site_id, x.label });
                    table.CheckConstraint("ck_aliases_closed", "closed_at IS NULL OR deployment_id IS NULL");
                    table.CheckConstraint("ck_aliases_kind", "(kind = 'branch' AND pull_request IS NULL AND closed_at IS NULL) OR (kind = 'pull_request' AND pull_request >= 1)");
                    table.CheckConstraint("ck_aliases_label", "label ~ '^[a-z0-9]([a-z0-9-]{0,59}[a-z0-9])?$' AND position('--' in label) = 0");
                    table.ForeignKey(
                        name: "fk_aliases_sites_site_id",
                        column: x => x.site_id,
                        principalSchema: "sites",
                        principalTable: "sites",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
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
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false, defaultValue: "static"),
                    status = table.Column<string>(type: "text", nullable: false, defaultValue: "ready"),
                    failure_reason = table.Column<string>(type: "text", nullable: true),
                    exit_code = table.Column<long>(type: "bigint", nullable: true),
                    image_id = table.Column<string>(type: "text", nullable: true),
                    base_image = table.Column<string>(type: "text", nullable: true),
                    base_image_id = table.Column<string>(type: "text", nullable: true),
                    source_sha256 = table.Column<string>(type: "text", nullable: true),
                    log_lines = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    log_bytes = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    log_truncated = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    promote_on_ready = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    source = table.Column<string>(type: "text", nullable: false, defaultValue: "upload"),
                    git_repository = table.Column<string>(type: "text", nullable: true),
                    git_repository_id = table.Column<long>(type: "bigint", nullable: true),
                    git_branch = table.Column<string>(type: "text", nullable: true),
                    git_commit = table.Column<string>(type: "text", nullable: true),
                    git_pushed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    git_target = table.Column<string>(type: "text", nullable: true),
                    promoted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    rebuild_queued_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_deployments", x => x.id);
                    table.CheckConstraint("ck_deployments_archive_format", "archive_format IN ('zip', 'tar_gz')");
                    table.CheckConstraint("ck_deployments_failure", "(status = 'failed') = (failure_reason IS NOT NULL) AND (exit_code IS NULL OR failure_reason = 'exit_code') AND (failure_reason IS NULL OR failure_reason IN ('exit_code', 'timeout', 'out_of_memory', 'disk_limit', 'start_failed', 'source_invalid', 'source_too_large', 'source_missing', 'runtime_unavailable', 'queue_timeout', 'executor_unavailable', 'interrupted', 'internal', 'source_unavailable', 'limit_reached'))");
                    table.CheckConstraint("ck_deployments_file_count", "total_bytes >= 0 AND ((kind = 'static' AND status = 'ready' AND file_count >= 1) OR (kind = 'static' AND status = 'failed' AND file_count = 0) OR (kind = 'nextjs' AND file_count = 0))");
                    table.CheckConstraint("ck_deployments_git", "(source = 'upload' AND git_repository IS NULL AND git_repository_id IS NULL AND git_branch IS NULL AND git_commit IS NULL AND git_pushed_at IS NULL AND git_target IS NULL) OR (source = 'github' AND git_repository IS NOT NULL AND git_repository_id > 0 AND git_branch IS NOT NULL AND git_commit ~ '^[0-9a-f]{40}$' AND git_pushed_at IS NOT NULL AND git_target IN ('production', 'preview'))");
                    table.CheckConstraint("ck_deployments_kind", "kind IN ('static', 'nextjs')");
                    table.CheckConstraint("ck_deployments_log", "log_lines >= 0 AND log_bytes >= 0");
                    table.CheckConstraint("ck_deployments_source", "source IN ('upload', 'github')");
                    table.CheckConstraint("ck_deployments_status", "status IN ('queued', 'building', 'ready', 'failed', 'expired') AND (kind = 'nextjs' OR status = 'ready' OR (status = 'failed' AND source = 'github'))");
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
                name: "github_links",
                schema: "sites",
                columns: table => new
                {
                    site_id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    repository_id = table.Column<long>(type: "bigint", nullable: false),
                    repository = table.Column<string>(type: "text", nullable: false),
                    production_branch = table.Column<string>(type: "text", nullable: false),
                    folder = table.Column<string>(type: "text", nullable: false),
                    previews = table.Column<string>(type: "text", nullable: false, defaultValue: "all"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_github_links", x => x.site_id);
                    table.CheckConstraint("ck_github_links_branch", "octet_length(production_branch) BETWEEN 1 AND 255");
                    table.CheckConstraint("ck_github_links_folder", "octet_length(folder) <= 1024");
                    table.CheckConstraint("ck_github_links_previews", "previews IN ('all', 'pull_requests', 'none')");
                    table.CheckConstraint("ck_github_links_repository_id", "repository_id > 0");
                    table.ForeignKey(
                        name: "fk_github_links_sites_site_id",
                        column: x => x.site_id,
                        principalSchema: "sites",
                        principalTable: "sites",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "build_logs",
                schema: "sites",
                columns: table => new
                {
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    seq = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    stream = table.Column<short>(type: "smallint", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_build_logs", x => new { x.deployment_id, x.seq });
                    table.CheckConstraint("ck_build_logs_seq", "seq >= 1");
                    table.CheckConstraint("ck_build_logs_stream", "stream IN (1, 2, 3)");
                    table.CheckConstraint("ck_build_logs_text", "octet_length(text) <= 16384");
                    table.ForeignKey(
                        name: "fk_build_logs_deployments_deployment_id",
                        column: x => x.deployment_id,
                        principalSchema: "sites",
                        principalTable: "deployments",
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
                name: "ix_aliases_project_id",
                schema: "sites",
                table: "aliases",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_aliases_site_id_deployment_id",
                schema: "sites",
                table: "aliases",
                columns: new[] { "site_id", "deployment_id" });

            migrationBuilder.CreateIndex(
                name: "ux_aliases_site_id_branch",
                schema: "sites",
                table: "aliases",
                columns: new[] { "site_id", "branch" },
                unique: true,
                filter: "kind = 'branch'");

            migrationBuilder.CreateIndex(
                name: "ux_aliases_site_id_pull_request",
                schema: "sites",
                table: "aliases",
                columns: new[] { "site_id", "pull_request" },
                unique: true,
                filter: "kind = 'pull_request'");

            migrationBuilder.CreateIndex(
                name: "ix_blobs_project_id",
                schema: "sites",
                table: "blobs",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_build_logs_project_id",
                schema: "sites",
                table: "build_logs",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_deployment_files_project_id",
                schema: "sites",
                table: "deployment_files",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_deployments_active_project_id",
                schema: "sites",
                table: "deployments",
                column: "project_id",
                filter: "status IN ('queued', 'building')");

            migrationBuilder.CreateIndex(
                name: "ix_deployments_active_status_created_at",
                schema: "sites",
                table: "deployments",
                columns: new[] { "status", "created_at" },
                filter: "status IN ('queued', 'building')");

            migrationBuilder.CreateIndex(
                name: "ix_deployments_preview_site_id_created_at",
                schema: "sites",
                table: "deployments",
                columns: new[] { "site_id", "created_at" },
                filter: "git_target = 'preview'");

            migrationBuilder.CreateIndex(
                name: "ix_deployments_site_id_created_at",
                schema: "sites",
                table: "deployments",
                columns: new[] { "site_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_deployments_site_id_git_branch",
                schema: "sites",
                table: "deployments",
                columns: new[] { "site_id", "git_branch", "git_pushed_at" },
                descending: new[] { false, false, true },
                filter: "git_branch IS NOT NULL");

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
                name: "ix_github_links_project_id",
                schema: "sites",
                table: "github_links",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_github_links_repository_id",
                schema: "sites",
                table: "github_links",
                column: "repository_id");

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
            migrationBuilder.EnableProjectWall("sites", "build_logs");
            migrationBuilder.EnableProjectWall("sites", "github_links");
            migrationBuilder.EnableProjectWall("sites", "aliases");

            // Spec 0076, AC-8: a pointer names one of the site's own deployments, never another site's.
            migrationBuilder.Sql("""
                ALTER TABLE sites.sites
                  ADD CONSTRAINT fk_sites_production_deployment FOREIGN KEY (id, production_deployment_id) REFERENCES sites.deployments (site_id, id),
                  ADD CONSTRAINT fk_sites_previous_production_deployment FOREIGN KEY (id, previous_production_deployment_id) REFERENCES sites.deployments (site_id, id);
                """);

            // Spec 0076, AC-10: the host branch's one read across projects, by site name and an optional deployment. Runs as
            // its owner, which passes the wall; only the app login may run it. The production address (no deployment) gets the
            // production deployment and env_production; a preview address its own deployment of this site and env_preview.
            // Spec 0082 adds the deployment's kind, status and image (the image never leaves orvano). Spec 0087 adds an alias
            // label: an open alias of the site serves the deployment it names, as that deployment's preview.
            migrationBuilder.Sql("""
                CREATE FUNCTION sites.find_route(p_name text, p_deployment uuid, p_alias text)
                  RETURNS TABLE (project_id uuid, site_id uuid, deployment_id uuid, fallback text, env jsonb, kind text, status text, image_id text)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT s.project_id, s.id, d.id, d.fallback,
                         CASE WHEN p_deployment IS NULL AND p_alias IS NULL THEN s.env_production ELSE s.env_preview END,
                         d.kind, d.status, d.image_id
                  FROM sites.sites s
                  LEFT JOIN sites.aliases a ON p_alias IS NOT NULL AND a.site_id = s.id AND a.label = p_alias AND a.closed_at IS NULL
                  JOIN sites.deployments d ON d.site_id = s.id
                   AND d.id = CASE WHEN p_alias IS NOT NULL THEN a.deployment_id ELSE coalesce(p_deployment, s.production_deployment_id) END
                  WHERE s.name = p_name
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION sites.find_route(text, uuid, text) FROM PUBLIC;");

            // Spec 0087, AC-8: an alias names one of its own site's deployments. NO ACTION: the preview prune never deletes a
            // deployment an alias names, and a site's delete removes its aliases first by cascade.
            migrationBuilder.Sql("""
                ALTER TABLE sites.aliases
                  ADD CONSTRAINT fk_aliases_site_deployment FOREIGN KEY (site_id, deployment_id) REFERENCES sites.deployments (site_id, id);
                """);

            // Spec 0087, AC-5: the sites linked to a pushed repository, across projects, with whether an open pull request
            // alias of each site has the pushed branch as its head; at most p_limit in site order, and the full count.
            migrationBuilder.Sql("""
                CREATE FUNCTION sites.find_github_links(p_repository_id bigint, p_branch text, p_limit integer)
                  RETURNS TABLE (project_id uuid, site_id uuid, folder text, production_branch text, previews text, has_pull_request boolean, total bigint)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT l.project_id, l.site_id, l.folder, l.production_branch, l.previews,
                         EXISTS (SELECT 1 FROM sites.aliases a
                                  WHERE a.site_id = l.site_id AND a.kind = 'pull_request' AND a.closed_at IS NULL AND a.branch = p_branch),
                         count(*) OVER ()
                  FROM sites.github_links l
                  WHERE l.repository_id = p_repository_id
                  ORDER BY l.site_id
                  LIMIT p_limit
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION sites.find_github_links(bigint, text, integer) FROM PUBLIC;");

            // Spec 0087, AC-13: the sites that hold something the preview prune deletes, across projects: a closed alias closed
            // before p_before, an alias unchanged since p_idle_before, or a final preview deployment made before p_before that
            // was never in production and that no pointer, alias or custom domain names.
            migrationBuilder.Sql("""
                CREATE FUNCTION sites.prunable_sites(p_before timestamptz, p_idle_before timestamptz, p_limit integer)
                  RETURNS TABLE (site_id uuid, project_id uuid)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT s.id, s.project_id FROM sites.sites s
                  WHERE EXISTS (SELECT 1 FROM sites.aliases a
                                 WHERE a.site_id = s.id AND (a.closed_at < p_before OR a.updated_at < p_idle_before))
                     OR EXISTS (SELECT 1 FROM sites.deployments d
                                 WHERE d.site_id = s.id AND d.git_target = 'preview' AND d.status IN ('ready', 'failed', 'expired')
                                   AND d.created_at < p_before AND d.promoted_at IS NULL
                                   AND d.id IS DISTINCT FROM s.production_deployment_id AND d.id IS DISTINCT FROM s.previous_production_deployment_id
                                   AND NOT EXISTS (SELECT 1 FROM sites.aliases a WHERE a.site_id = s.id AND a.deployment_id = d.id)
                                   AND NOT EXISTS (SELECT 1 FROM sites.domains m WHERE m.site_id = s.id AND m.deployment_id = d.id))
                  ORDER BY s.id
                  LIMIT p_limit
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION sites.prunable_sites(timestamptz, timestamptz, integer) FROM PUBLIC;");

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
            migrationBuilder.Sql("DROP FUNCTION sites.prunable_sites(timestamptz, timestamptz, integer);");
            migrationBuilder.Sql("DROP FUNCTION sites.find_github_links(bigint, text, integer);");
            migrationBuilder.Sql("ALTER TABLE sites.aliases DROP CONSTRAINT fk_aliases_site_deployment;");
            migrationBuilder.Sql("DROP FUNCTION sites.find_route(text, uuid, text);");
            migrationBuilder.Sql("ALTER TABLE sites.sites DROP CONSTRAINT fk_sites_production_deployment, DROP CONSTRAINT fk_sites_previous_production_deployment;");
            migrationBuilder.DropTable(
                name: "aliases",
                schema: "sites");

            migrationBuilder.DropTable(
                name: "blobs",
                schema: "sites");

            migrationBuilder.DropTable(
                name: "build_logs",
                schema: "sites");

            migrationBuilder.DropTable(
                name: "deployment_files",
                schema: "sites");

            migrationBuilder.DropTable(
                name: "domains",
                schema: "sites");

            migrationBuilder.DropTable(
                name: "github_links",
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
