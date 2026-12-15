using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Orvano.Infrastructure.Database;

#nullable disable

namespace Orvano.Modules.Functions.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InitialFunctions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "functions");

            migrationBuilder.CreateTable(
                name: "functions",
                schema: "functions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    runtime = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    timeout_ms = table.Column<int>(type: "integer", nullable: false, defaultValue: 15000),
                    memory_mb = table.Column<int>(type: "integer", nullable: false, defaultValue: 256),
                    concurrency = table.Column<int>(type: "integer", nullable: false, defaultValue: 5),
                    invoke_rules = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]")
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_functions", x => x.id);
                    table.CheckConstraint("ck_functions_concurrency", "concurrency BETWEEN 1 AND 100");
                    table.CheckConstraint("ck_functions_invoke_rules", "cardinality(invoke_rules) <= 50");
                    table.CheckConstraint("ck_functions_memory_mb", "memory_mb BETWEEN 128 AND 2048");
                    table.CheckConstraint("ck_functions_name", "name ~ '^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$'");
                    table.CheckConstraint("ck_functions_runtime", "runtime IN ('node22', 'dart3', 'dotnet10')");
                    table.CheckConstraint("ck_functions_timeout_ms", "timeout_ms BETWEEN 1000 AND 300000");
                });

            migrationBuilder.CreateTable(
                name: "secrets",
                schema: "functions",
                columns: table => new
                {
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    value = table.Column<byte[]>(type: "bytea", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_secrets", x => new { x.project_id, x.name });
                    table.CheckConstraint("ck_secrets_name", "name ~ '^[A-Za-z_][A-Za-z0-9_]{0,127}$'");
                });

            migrationBuilder.CreateTable(
                name: "builds",
                schema: "functions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    function_id = table.Column<Guid>(type: "uuid", nullable: false),
                    runtime = table.Column<string>(type: "text", nullable: false),
                    base_image = table.Column<string>(type: "text", nullable: false),
                    base_image_id = table.Column<string>(type: "text", nullable: true),
                    image_id = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    failure_reason = table.Column<string>(type: "text", nullable: true),
                    exit_code = table.Column<long>(type: "bigint", nullable: true),
                    source_format = table.Column<string>(type: "text", nullable: false),
                    source_bytes = table.Column<long>(type: "bigint", nullable: false),
                    source_sha256 = table.Column<string>(type: "text", nullable: false),
                    log_lines = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    log_bytes = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    log_truncated = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    deploy = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    git_repository = table.Column<string>(type: "text", nullable: true),
                    git_branch = table.Column<string>(type: "text", nullable: true),
                    git_commit = table.Column<string>(type: "text", nullable: true),
                    git_pushed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    rebuild_queued_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_builds", x => x.id);
                    table.CheckConstraint("ck_builds_counts", "source_bytes >= 0 AND log_lines >= 0 AND log_bytes >= 0");
                    table.CheckConstraint("ck_builds_exit_code", "exit_code IS NULL OR failure_reason = 'exit_code'");
                    table.CheckConstraint("ck_builds_failure_reason", "(failure_reason IS NULL OR failure_reason IN ('exit_code', 'timeout', 'out_of_memory', 'disk_limit', 'start_failed', 'source_invalid', 'source_too_large', 'source_missing', 'runtime_unavailable', 'queue_timeout', 'executor_unavailable', 'interrupted', 'internal', 'source_unavailable')) AND ((status = 'failed') = (failure_reason IS NOT NULL))");
                    table.CheckConstraint("ck_builds_finished_at", "(status IN ('succeeded', 'failed', 'canceled')) = (finished_at IS NOT NULL)");
                    table.CheckConstraint("ck_builds_git", "(source_format = 'github') = (git_repository IS NOT NULL) AND (git_repository IS NULL) = (git_branch IS NULL) AND (git_repository IS NULL) = (git_commit IS NULL) AND (git_repository IS NULL) = (git_pushed_at IS NULL) AND (git_commit IS NULL OR git_commit ~ '^[0-9a-f]{40}$')");
                    table.CheckConstraint("ck_builds_image_id", "status <> 'succeeded' OR image_id IS NOT NULL");
                    table.CheckConstraint("ck_builds_runtime", "runtime IN ('node22', 'dart3', 'dotnet10')");
                    table.CheckConstraint("ck_builds_source_format", "source_format IN ('zip', 'tar_gz', 'inline', 'github')");
                    table.CheckConstraint("ck_builds_status", "status IN ('queued', 'building', 'succeeded', 'failed', 'canceled')");
                    table.ForeignKey(
                        name: "fk_builds_functions_function_id",
                        column: x => x.function_id,
                        principalSchema: "functions",
                        principalTable: "functions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "github_links",
                schema: "functions",
                columns: table => new
                {
                    function_id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    repository_id = table.Column<long>(type: "bigint", nullable: false),
                    repository = table.Column<string>(type: "text", nullable: false),
                    branch = table.Column<string>(type: "text", nullable: false),
                    folder = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_github_links", x => x.function_id);
                    table.CheckConstraint("ck_github_links_branch", "octet_length(branch) BETWEEN 1 AND 255");
                    table.CheckConstraint("ck_github_links_folder", "octet_length(folder) <= 1024");
                    table.CheckConstraint("ck_github_links_repository", "char_length(repository) BETWEEN 3 AND 140");
                    table.CheckConstraint("ck_github_links_repository_id", "repository_id > 0");
                    table.ForeignKey(
                        name: "fk_github_links_functions_function_id",
                        column: x => x.function_id,
                        principalSchema: "functions",
                        principalTable: "functions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "runs",
                schema: "functions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    function_id = table.Column<Guid>(type: "uuid", nullable: false),
                    deployment_id = table.Column<Guid>(type: "uuid", nullable: true),
                    parent_run_id = table.Column<Guid>(type: "uuid", nullable: true),
                    trigger = table.Column<string>(type: "text", nullable: false),
                    trigger_id = table.Column<Guid>(type: "uuid", nullable: true),
                    caller_type = table.Column<string>(type: "text", nullable: false),
                    caller_id = table.Column<Guid>(type: "uuid", nullable: true),
                    method = table.Column<string>(type: "text", nullable: false),
                    depth = table.Column<short>(type: "smallint", nullable: false),
                    request_id = table.Column<Guid>(type: "uuid", nullable: false),
                    outcome = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<int>(type: "integer", nullable: true),
                    duration_ms = table.Column<long>(type: "bigint", nullable: false),
                    cold_start = table.Column<bool>(type: "boolean", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    logs = table.Column<string>(type: "jsonb", nullable: false),
                    logs_dropped = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    logs_complete = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_runs", x => x.id);
                    table.CheckConstraint("ck_runs_caller_id", "(caller_type IN ('guest', 'system')) = (caller_id IS NULL)");
                    table.CheckConstraint("ck_runs_caller_type", "caller_type IN ('guest', 'user', 'api_key', 'agent', 'function', 'account', 'system')");
                    table.CheckConstraint("ck_runs_counts", "duration_ms >= 0 AND logs_dropped >= 0");
                    table.CheckConstraint("ck_runs_deployment_id", "deployment_id IS NOT NULL OR outcome IN ('not_deployed', 'depth_exceeded')");
                    table.CheckConstraint("ck_runs_depth", "depth BETWEEN 1 AND 11");
                    table.CheckConstraint("ck_runs_outcome", "outcome IN ('ok', 'timeout', 'out_of_memory', 'crashed', 'start_failed', 'response_too_large', 'bad_answer', 'busy', 'unavailable', 'failed', 'canceled', 'not_deployed', 'secrets_unavailable', 'depth_exceeded')");
                    table.CheckConstraint("ck_runs_refusal", "outcome NOT IN ('not_deployed', 'secrets_unavailable', 'depth_exceeded') OR trigger IN ('event', 'cron')");
                    table.CheckConstraint("ck_runs_status", "(outcome = 'ok') = (status IS NOT NULL) AND (status IS NULL OR status BETWEEN 200 AND 599)");
                    table.CheckConstraint("ck_runs_trigger", "trigger IN ('http', 'call', 'event', 'cron')");
                    table.CheckConstraint("ck_runs_trigger_id", "(trigger IN ('event', 'cron')) = (trigger_id IS NOT NULL)");
                    table.ForeignKey(
                        name: "fk_runs_functions_function_id",
                        column: x => x.function_id,
                        principalSchema: "functions",
                        principalTable: "functions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "triggers",
                schema: "functions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    function_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    events = table.Column<string[]>(type: "text[]", nullable: true),
                    cron = table.Column<string>(type: "text", nullable: true),
                    time_zone = table.Column<string>(type: "text", nullable: true),
                    description = table.Column<string>(type: "text", nullable: true),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    armed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    dropped_firings = table.Column<long>(type: "bigint", nullable: false, defaultValue: 0L),
                    last_dropped_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_triggers", x => x.id);
                    table.CheckConstraint("ck_triggers_cron", "(kind = 'cron') = (cron IS NOT NULL) AND (kind = 'cron') = (time_zone IS NOT NULL)");
                    table.CheckConstraint("ck_triggers_description", "description IS NULL OR char_length(description) <= 200");
                    table.CheckConstraint("ck_triggers_dropped", "dropped_firings >= 0");
                    table.CheckConstraint("ck_triggers_event", "(kind = 'event') = (events IS NOT NULL) AND (events IS NULL OR cardinality(events) BETWEEN 1 AND 20)");
                    table.CheckConstraint("ck_triggers_kind", "kind IN ('event', 'cron')");
                    table.ForeignKey(
                        name: "fk_triggers_functions_function_id",
                        column: x => x.function_id,
                        principalSchema: "functions",
                        principalTable: "functions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "build_logs",
                schema: "functions",
                columns: table => new
                {
                    build_id = table.Column<Guid>(type: "uuid", nullable: false),
                    seq = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    stream = table.Column<short>(type: "smallint", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_build_logs", x => new { x.build_id, x.seq });
                    table.CheckConstraint("ck_build_logs_seq", "seq >= 1");
                    table.CheckConstraint("ck_build_logs_stream", "stream IN (1, 2, 3)");
                    table.CheckConstraint("ck_build_logs_text", "octet_length(text) <= 16384");
                    table.ForeignKey(
                        name: "fk_build_logs_builds_build_id",
                        column: x => x.build_id,
                        principalSchema: "functions",
                        principalTable: "builds",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "deployments",
                schema: "functions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    function_id = table.Column<Guid>(type: "uuid", nullable: false),
                    build_id = table.Column<Guid>(type: "uuid", nullable: false),
                    active = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    activated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_deployments", x => x.id);
                    table.ForeignKey(
                        name: "fk_deployments_builds_build_id",
                        column: x => x.build_id,
                        principalSchema: "functions",
                        principalTable: "builds",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "fk_deployments_functions_function_id",
                        column: x => x.function_id,
                        principalSchema: "functions",
                        principalTable: "functions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "trigger_firings",
                schema: "functions",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    trigger_id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_type = table.Column<string>(type: "text", nullable: false),
                    depth = table.Column<short>(type: "smallint", nullable: false),
                    parent_run_id = table.Column<Guid>(type: "uuid", nullable: true),
                    body = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_trigger_firings", x => x.id);
                    table.CheckConstraint("ck_trigger_firings_depth", "depth BETWEEN 1 AND 10");
                    table.ForeignKey(
                        name: "fk_trigger_firings_triggers_trigger_id",
                        column: x => x.trigger_id,
                        principalSchema: "functions",
                        principalTable: "triggers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_build_logs_project_id",
                schema: "functions",
                table: "build_logs",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_builds_function_id_created_at",
                schema: "functions",
                table: "builds",
                columns: new[] { "function_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_builds_function_id_git_pushed_at",
                schema: "functions",
                table: "builds",
                columns: new[] { "function_id", "git_pushed_at" },
                descending: new[] { false, true },
                filter: "git_pushed_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_builds_project_id",
                schema: "functions",
                table: "builds",
                columns: new[] { "project_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_builds_project_id_active",
                schema: "functions",
                table: "builds",
                column: "project_id",
                filter: "status IN ('queued', 'building')");

            migrationBuilder.CreateIndex(
                name: "ix_builds_status_created_at",
                schema: "functions",
                table: "builds",
                columns: new[] { "status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_deployments_function_id_created_at",
                schema: "functions",
                table: "deployments",
                columns: new[] { "function_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_deployments_project_id",
                schema: "functions",
                table: "deployments",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ux_deployments_build_id",
                schema: "functions",
                table: "deployments",
                column: "build_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ux_deployments_function_id_active",
                schema: "functions",
                table: "deployments",
                column: "function_id",
                unique: true,
                filter: "active");

            migrationBuilder.CreateIndex(
                name: "ux_functions_project_id_name",
                schema: "functions",
                table: "functions",
                columns: new[] { "project_id", "name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_github_links_project_id",
                schema: "functions",
                table: "github_links",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_github_links_repository_id_branch",
                schema: "functions",
                table: "github_links",
                columns: new[] { "repository_id", "branch" });

            migrationBuilder.CreateIndex(
                name: "ix_runs_function_id_started_at",
                schema: "functions",
                table: "runs",
                columns: new[] { "function_id", "started_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_runs_project_id_started_at",
                schema: "functions",
                table: "runs",
                columns: new[] { "project_id", "started_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_runs_started_at",
                schema: "functions",
                table: "runs",
                column: "started_at");

            migrationBuilder.CreateIndex(
                name: "ix_runs_trigger_id_started_at",
                schema: "functions",
                table: "runs",
                columns: new[] { "trigger_id", "started_at", "id" },
                descending: new[] { false, true, true },
                filter: "trigger_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_trigger_firings_created_at",
                schema: "functions",
                table: "trigger_firings",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_trigger_firings_project_id",
                schema: "functions",
                table: "trigger_firings",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ux_trigger_firings_trigger_id_event_id",
                schema: "functions",
                table: "trigger_firings",
                columns: new[] { "trigger_id", "event_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_triggers_function_id_created_at",
                schema: "functions",
                table: "triggers",
                columns: new[] { "function_id", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_triggers_project_id_kind",
                schema: "functions",
                table: "triggers",
                columns: new[] { "project_id", "kind" });

            // Spec 0055, spec 0060, spec 0062, spec 0064 and spec 0066: every table sits behind the project wall; their leading
            // project_id indexes (the secrets key) serve it.
            migrationBuilder.EnableProjectWall("functions", "functions");
            migrationBuilder.EnableProjectWall("functions", "builds");
            migrationBuilder.EnableProjectWall("functions", "build_logs");
            migrationBuilder.EnableProjectWall("functions", "deployments");
            migrationBuilder.EnableProjectWall("functions", "secrets");
            migrationBuilder.EnableProjectWall("functions", "runs");
            migrationBuilder.EnableProjectWall("functions", "triggers");
            migrationBuilder.EnableProjectWall("functions", "trigger_firings");
            migrationBuilder.EnableProjectWall("functions", "github_links");

            // Spec 0066, AC-7: the one read of GitHub links across projects, by repository ID and branch only, for the push
            // target. Runs as its owner, which passes the wall; only the app login may run it.
            migrationBuilder.Sql("""
                CREATE FUNCTION functions.find_github_links(p_repository_id bigint, p_branch text)
                  RETURNS TABLE (project_id uuid, function_id uuid, folder text)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT l.project_id, l.function_id, l.folder
                  FROM functions.github_links l
                  WHERE l.repository_id = p_repository_id AND l.branch = p_branch
                  ORDER BY l.function_id
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION functions.find_github_links(bigint, text) FROM PUBLIC;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION functions.find_github_links(bigint, text);");

            migrationBuilder.DropTable(
                name: "build_logs",
                schema: "functions");

            migrationBuilder.DropTable(
                name: "deployments",
                schema: "functions");

            migrationBuilder.DropTable(
                name: "github_links",
                schema: "functions");

            migrationBuilder.DropTable(
                name: "runs",
                schema: "functions");

            migrationBuilder.DropTable(
                name: "secrets",
                schema: "functions");

            migrationBuilder.DropTable(
                name: "trigger_firings",
                schema: "functions");

            migrationBuilder.DropTable(
                name: "builds",
                schema: "functions");

            migrationBuilder.DropTable(
                name: "triggers",
                schema: "functions");

            migrationBuilder.DropTable(
                name: "functions",
                schema: "functions");
        }
    }
}
