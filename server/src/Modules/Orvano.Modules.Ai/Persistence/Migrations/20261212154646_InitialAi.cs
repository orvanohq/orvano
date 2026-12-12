using System;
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
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_agent_tokens", x => x.id);
                    table.CheckConstraint("ck_agent_tokens_name", "char_length(name) BETWEEN 1 AND 63");
                    table.CheckConstraint("ck_agent_tokens_revoked_reason", "(revoked_at IS NULL AND revoked_reason IS NULL) OR (revoked_at IS NOT NULL AND revoked_reason IN ('person', 'agent', 'issuer_signed_out', 'issuer_password_changed', 'issuer_password_reset', 'issuer_deleted', 'issuer_removed'))");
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
                    table.CheckConstraint("ck_approvals_kind", "kind IN ('migration')");
                    table.CheckConstraint("ck_approvals_note", "note IS NULL OR char_length(note) BETWEEN 1 AND 500");
                    table.CheckConstraint("ck_approvals_reason", "reason IS NULL OR char_length(reason) BETWEEN 1 AND 500");
                    table.CheckConstraint("ck_approvals_status", "status IN ('pending', 'approved', 'rejected', 'voided')");
                    table.CheckConstraint("ck_approvals_title", "char_length(title) BETWEEN 1 AND 300");
                    table.CheckConstraint("ck_approvals_via", "via IN ('api', 'mcp')");
                    table.CheckConstraint("ck_approvals_void_reason", "(status = 'voided') = (void_reason IS NOT NULL) AND (void_reason IS NULL OR void_reason IN ('plan_missing', 'plan_applied', 'plan_expired', 'plan_stale', 'plan_invalid', 'plan_changed', 'agent_revoked', 'agent_expired', 'issuer_inactive', 'issuer_role', 'scope_missing'))");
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

            // The ending job's read of one issuer's live tokens across projects: IDs, projects and times only.
            migrationBuilder.Sql("""
                CREATE FUNCTION ai.find_issuer_tokens(p_account_id uuid)
                  RETURNS TABLE (id uuid, project_id uuid, organization_id uuid, created_at timestamptz)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT t.id, t.project_id, t.organization_id, t.created_at
                  FROM ai.agent_tokens t
                  WHERE t.issued_by = p_account_id AND t.revoked_at IS NULL
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION ai.find_issuer_tokens(uuid) FROM PUBLIC;");

            // Spec 0061: the decided list and the trim read approvals by when they ended. EF Core models no expression index.
            migrationBuilder.Sql("CREATE INDEX ix_approvals_project_ended ON ai.approvals (project_id, (coalesce(decided_at, expires_at)), id);");
            migrationBuilder.EnableProjectWall("ai", "approvals");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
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
        }
    }
}
