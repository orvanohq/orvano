using System;
using System.Net;
using Microsoft.EntityFrameworkCore.Migrations;
using Orvano.Infrastructure.Database;

#nullable disable

namespace Orvano.Modules.Ai.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InitialAi : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "ai");

            migrationBuilder.CreateTable(
                name: "agent_tokens",
                schema: "ai",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    secret_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    secret_hint = table.Column<string>(type: "text", nullable: false),
                    scopes = table.Column<string[]>(type: "text[]", nullable: false),
                    dry_run_only = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    issued_by = table.Column<Guid>(type: "uuid", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    revoked_reason = table.Column<string>(type: "text", nullable: true),
                    last_used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    oauth_client_id = table.Column<Guid>(type: "uuid", nullable: true),
                    authorized_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_agent_tokens", x => x.id);
                    table.CheckConstraint("ck_agent_tokens_authorized_at", "authorized_at <= created_at");
                    table.CheckConstraint("ck_agent_tokens_name", "char_length(name) BETWEEN 1 AND 63");
                    table.CheckConstraint("ck_agent_tokens_revoked_reason", "(revoked_at IS NULL AND revoked_reason IS NULL) OR (revoked_at IS NOT NULL AND revoked_reason IN ('person', 'agent', 'issuer_signed_out', 'issuer_password_changed', 'issuer_password_reset', 'issuer_deleted', 'issuer_removed', 'oauth_code_reused'))");
                    table.CheckConstraint("ck_agent_tokens_scopes", "cardinality(scopes) >= 1");
                    table.CheckConstraint("ck_agent_tokens_secret_hash", "octet_length(secret_hash) = 32");
                    table.CheckConstraint("ck_agent_tokens_secret_hint", "char_length(secret_hint) = 4");
                });

            migrationBuilder.CreateTable(
                name: "approvals",
                schema: "ai",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    target_id = table.Column<Guid>(type: "uuid", nullable: false),
                    target_display_id = table.Column<string>(type: "text", nullable: false),
                    agent_token_id = table.Column<Guid>(type: "uuid", nullable: false),
                    agent_name = table.Column<string>(type: "text", nullable: false),
                    issued_by = table.Column<Guid>(type: "uuid", nullable: false),
                    via = table.Column<string>(type: "text", nullable: false),
                    title = table.Column<string>(type: "text", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: true),
                    preview = table.Column<string>(type: "jsonb", nullable: false),
                    digest = table.Column<byte[]>(type: "bytea", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    void_reason = table.Column<string>(type: "text", nullable: true),
                    note = table.Column<string>(type: "text", nullable: true),
                    decided_by = table.Column<Guid>(type: "uuid", nullable: true),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_approvals", x => x.id);
                    table.CheckConstraint("ck_approvals_decided", "(status = 'pending') = (decided_at IS NULL)");
                    table.CheckConstraint("ck_approvals_digest", "octet_length(digest) = 32");
                    table.CheckConstraint("ck_approvals_kind", "kind IN ('migration', 'bucket_delete', 'function_delete', 'site_delete', 'database_delete')");
                    table.CheckConstraint("ck_approvals_note", "note IS NULL OR char_length(note) BETWEEN 1 AND 500");
                    table.CheckConstraint("ck_approvals_reason", "reason IS NULL OR char_length(reason) BETWEEN 1 AND 500");
                    table.CheckConstraint("ck_approvals_status", "status IN ('pending', 'approved', 'rejected', 'voided')");
                    table.CheckConstraint("ck_approvals_title", "char_length(title) BETWEEN 1 AND 300");
                    table.CheckConstraint("ck_approvals_via", "via IN ('api', 'mcp')");
                    table.CheckConstraint("ck_approvals_void_reason", "(status = 'voided') = (void_reason IS NOT NULL) AND (void_reason IS NULL OR void_reason IN ('plan_missing', 'plan_applied', 'plan_expired', 'plan_stale', 'plan_invalid', 'plan_changed', 'agent_revoked', 'agent_expired', 'issuer_inactive', 'issuer_role', 'scope_missing', 'target_missing', 'target_changed'))");
                });

            migrationBuilder.CreateTable(
                name: "oauth_clients",
                schema: "ai",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    client_id = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    redirect_uris = table.Column<string[]>(type: "text[]", nullable: false),
                    created_ip = table.Column<IPAddress>(type: "inet", nullable: true),
                    metadata_fetched_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_oauth_clients", x => x.id);
                    table.CheckConstraint("ck_oauth_clients_client_id", "char_length(client_id) BETWEEN 1 AND 512");
                    table.CheckConstraint("ck_oauth_clients_fetched", "(kind = 'metadata_document') = (metadata_fetched_at IS NOT NULL)");
                    table.CheckConstraint("ck_oauth_clients_kind", "kind IN ('registered', 'metadata_document')");
                    table.CheckConstraint("ck_oauth_clients_name", "char_length(name) BETWEEN 1 AND 200");
                    table.CheckConstraint("ck_oauth_clients_redirect_uris", "cardinality(redirect_uris) BETWEEN 1 AND 20");
                });

            migrationBuilder.CreateTable(
                name: "oauth_codes",
                schema: "ai",
                columns: table => new
                {
                    code_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_id = table.Column<Guid>(type: "uuid", nullable: false),
                    redirect_uri = table.Column<string>(type: "text", nullable: false),
                    code_challenge = table.Column<string>(type: "text", nullable: false),
                    resource = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    scopes = table.Column<string[]>(type: "text[]", nullable: false),
                    lifetime_seconds = table.Column<int>(type: "integer", nullable: false),
                    dry_run_only = table.Column<bool>(type: "boolean", nullable: false),
                    issued_by = table.Column<Guid>(type: "uuid", nullable: false),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    agent_token_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_oauth_codes", x => x.code_hash);
                    table.CheckConstraint("ck_oauth_codes_code_hash", "octet_length(code_hash) = 32");
                    table.CheckConstraint("ck_oauth_codes_lifetime", "lifetime_seconds >= 300");
                    table.CheckConstraint("ck_oauth_codes_name", "char_length(name) BETWEEN 1 AND 63");
                    table.CheckConstraint("ck_oauth_codes_scopes", "cardinality(scopes) >= 1");
                    table.CheckConstraint("ck_oauth_codes_token", "agent_token_id IS NULL OR used_at IS NOT NULL");
                    table.ForeignKey(
                        name: "fk_oauth_codes_client",
                        column: x => x.client_id,
                        principalSchema: "ai",
                        principalTable: "oauth_clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "oauth_requests",
                schema: "ai",
                columns: table => new
                {
                    handle_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    client_id = table.Column<Guid>(type: "uuid", nullable: false),
                    redirect_uri = table.Column<string>(type: "text", nullable: false),
                    code_challenge = table.Column<string>(type: "text", nullable: false),
                    state = table.Column<string>(type: "text", nullable: true),
                    requested_scopes = table.Column<string[]>(type: "text[]", nullable: false),
                    resource = table.Column<string>(type: "text", nullable: false),
                    client_ip = table.Column<IPAddress>(type: "inet", nullable: true),
                    user_agent = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    decided_by = table.Column<Guid>(type: "uuid", nullable: true),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_oauth_requests", x => x.handle_hash);
                    table.CheckConstraint("ck_oauth_requests_code_challenge", "char_length(code_challenge) BETWEEN 43 AND 128");
                    table.CheckConstraint("ck_oauth_requests_decided", "(status = 'pending') = (decided_at IS NULL) AND (decided_at IS NULL) = (decided_by IS NULL)");
                    table.CheckConstraint("ck_oauth_requests_handle_hash", "octet_length(handle_hash) = 32");
                    table.CheckConstraint("ck_oauth_requests_state", "state IS NULL OR char_length(state) BETWEEN 1 AND 2048");
                    table.CheckConstraint("ck_oauth_requests_status", "status IN ('pending', 'approved', 'denied')");
                    table.CheckConstraint("ck_oauth_requests_user_agent", "user_agent IS NULL OR char_length(user_agent) <= 512");
                    table.ForeignKey(
                        name: "fk_oauth_requests_client",
                        column: x => x.client_id,
                        principalSchema: "ai",
                        principalTable: "oauth_clients",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_agent_tokens_issued_by",
                schema: "ai",
                table: "agent_tokens",
                column: "issued_by",
                filter: "revoked_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_agent_tokens_project_id_id",
                schema: "ai",
                table: "agent_tokens",
                columns: new[] { "project_id", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_agent_tokens_secret_hash",
                schema: "ai",
                table: "agent_tokens",
                column: "secret_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_approvals_project_id_id",
                schema: "ai",
                table: "approvals",
                columns: new[] { "project_id", "id" });

            migrationBuilder.CreateIndex(
                name: "ux_approvals_pending_target",
                schema: "ai",
                table: "approvals",
                columns: new[] { "project_id", "kind", "target_id", "agent_token_id" },
                unique: true,
                filter: "status = 'pending'");

            migrationBuilder.CreateIndex(
                name: "ix_oauth_clients_created_ip",
                schema: "ai",
                table: "oauth_clients",
                columns: new[] { "created_ip", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ux_oauth_clients_client_id",
                schema: "ai",
                table: "oauth_clients",
                column: "client_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_oauth_codes_client_id",
                schema: "ai",
                table: "oauth_codes",
                column: "client_id");

            migrationBuilder.CreateIndex(
                name: "ix_oauth_codes_issued_by",
                schema: "ai",
                table: "oauth_codes",
                column: "issued_by",
                filter: "used_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_oauth_codes_project_id",
                schema: "ai",
                table: "oauth_codes",
                columns: new[] { "project_id", "expires_at" });

            migrationBuilder.CreateIndex(
                name: "ix_oauth_requests_client_id",
                schema: "ai",
                table: "oauth_requests",
                column: "client_id");

            migrationBuilder.CreateIndex(
                name: "ix_oauth_requests_expires_at",
                schema: "ai",
                table: "oauth_requests",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "ix_oauth_requests_pending_ip",
                schema: "ai",
                table: "oauth_requests",
                column: "client_ip",
                filter: "status = 'pending'");

            // Spec 0033: the trim reads tokens by when they ended. EF Core models no expression index.
            migrationBuilder.Sql("CREATE INDEX ix_agent_tokens_ended ON ai.agent_tokens ((coalesce(revoked_at, expires_at)));");
            migrationBuilder.EnableProjectWall("ai", "agent_tokens");

            // The one read of tokens across projects: by the hash of a real token only. Runs as its owner, which passes the wall.
            migrationBuilder.Sql("""
                CREATE FUNCTION ai.find_agent_token(p_secret_hash bytea)
                  RETURNS TABLE (id uuid, project_id uuid, organization_id uuid, name text, scopes text[], dry_run_only boolean,
                                 issued_by uuid, expires_at timestamptz, revoked_at timestamptz, last_used_at timestamptz)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT t.id, t.project_id, t.organization_id, t.name, t.scopes, t.dry_run_only, t.issued_by, t.expires_at, t.revoked_at, t.last_used_at
                  FROM ai.agent_tokens t
                  WHERE t.secret_hash = p_secret_hash
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION ai.find_agent_token(bytea) FROM PUBLIC;");

            // The ending job's read of one issuer's live tokens across projects: IDs, projects and when each was
            // authorized (spec 0063, AC-18: the approval time for an OAuth token, else its creation).
            migrationBuilder.Sql("""
                CREATE FUNCTION ai.find_issuer_tokens(p_account_id uuid)
                  RETURNS TABLE (id uuid, project_id uuid, organization_id uuid, authorized_at timestamptz)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT t.id, t.project_id, t.organization_id, t.authorized_at
                  FROM ai.agent_tokens t
                  WHERE t.issued_by = p_account_id AND t.revoked_at IS NULL
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION ai.find_issuer_tokens(uuid) FROM PUBLIC;");

            // Spec 0061: the decided list and the trim read approvals by when they ended. EF Core models no expression index.
            migrationBuilder.Sql("CREATE INDEX ix_approvals_project_ended ON ai.approvals (project_id, (coalesce(decided_at, expires_at)), id);");
            migrationBuilder.EnableProjectWall("ai", "approvals");

            // Spec 0063: the client trim reads clients by when they were last used. EF Core models no expression index.
            migrationBuilder.Sql("CREATE INDEX ix_oauth_clients_idle ON ai.oauth_clients ((coalesce(last_used_at, created_at)));");
            migrationBuilder.EnableProjectWall("ai", "oauth_codes");

            // The token endpoint's read of a code's project, by the hash of a real code only (AC-21).
            migrationBuilder.Sql("""
                CREATE FUNCTION ai.find_oauth_code(p_code_hash bytea)
                  RETURNS TABLE (project_id uuid, organization_id uuid)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT c.project_id, c.organization_id FROM ai.oauth_codes c WHERE c.code_hash = p_code_hash
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION ai.find_oauth_code(bytea) FROM PUBLIC;");

            // The ending job's read of one issuer's unused codes across projects (AC-18): hashes, projects and times only.
            migrationBuilder.Sql("""
                CREATE FUNCTION ai.find_issuer_codes(p_account_id uuid)
                  RETURNS TABLE (code_hash bytea, project_id uuid, decided_at timestamptz)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT c.code_hash, c.project_id, c.decided_at FROM ai.oauth_codes c
                  WHERE c.issued_by = p_account_id AND c.used_at IS NULL
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION ai.find_issuer_codes(uuid) FROM PUBLIC;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION ai.find_issuer_codes(uuid);");
            migrationBuilder.Sql("DROP FUNCTION ai.find_oauth_code(bytea);");
            migrationBuilder.Sql("DROP INDEX ai.ix_oauth_clients_idle;");
            migrationBuilder.Sql("DROP FUNCTION ai.find_issuer_tokens(uuid);");
            migrationBuilder.Sql("DROP FUNCTION ai.find_agent_token(bytea);");
            migrationBuilder.Sql("DROP INDEX ai.ix_agent_tokens_ended;");
            migrationBuilder.Sql("DROP INDEX ai.ix_approvals_project_ended;");
            migrationBuilder.DropTable(
                name: "agent_tokens",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "approvals",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "oauth_codes",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "oauth_requests",
                schema: "ai");

            migrationBuilder.DropTable(
                name: "oauth_clients",
                schema: "ai");
        }
    }
}
