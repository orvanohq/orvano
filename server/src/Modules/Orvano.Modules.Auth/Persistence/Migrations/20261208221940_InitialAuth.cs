using System;
using System.Collections.Generic;
using System.Net;
using Microsoft.EntityFrameworkCore.Migrations;
using Orvano.Infrastructure.Database;

#nullable disable

namespace Orvano.Modules.Auth.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InitialAuth : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "auth");

            migrationBuilder.CreateTable(
                name: "accounts",
                schema: "auth",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    email = table.Column<string>(type: "text", nullable: false),
                    email_normalized = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    password_hash = table.Column<string>(type: "text", nullable: false),
                    password_changed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    pending_role = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_accounts", x => x.id);
                    table.CheckConstraint("ck_accounts_pending_role", "pending_role IN ('admin', 'developer', 'viewer')");
                });

            migrationBuilder.CreateTable(
                name: "oauth_flows",
                schema: "auth",
                columns: table => new
                {
                    state_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider = table.Column<string>(type: "text", nullable: false),
                    redirect_url = table.Column<string>(type: "text", nullable: false),
                    code_challenge = table.Column<string>(type: "text", nullable: false),
                    callback_url = table.Column<string>(type: "text", nullable: false),
                    create_user = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    code_hash = table.Column<byte[]>(type: "bytea", nullable: true),
                    subject = table.Column<string>(type: "text", nullable: true),
                    email = table.Column<string>(type: "text", nullable: true),
                    name = table.Column<string>(type: "text", nullable: true),
                    email_verified = table.Column<bool>(type: "boolean", nullable: true),
                    authorized_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_oauth_flows", x => x.state_hash);
                    table.CheckConstraint("ck_oauth_flows_code_hash", "code_hash IS NULL OR octet_length(code_hash) = 32");
                    table.CheckConstraint("ck_oauth_flows_provider", "provider IN ('google', 'apple')");
                    table.CheckConstraint("ck_oauth_flows_state_hash", "octet_length(state_hash) = 32");
                    table.CheckConstraint("ck_oauth_flows_subject", "(subject IS NULL) = (code_hash IS NULL)");
                });

            migrationBuilder.CreateTable(
                name: "oauth_providers",
                schema: "auth",
                columns: table => new
                {
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider = table.Column<string>(type: "text", nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    client_id = table.Column<string>(type: "text", nullable: false),
                    secret = table.Column<byte[]>(type: "bytea", nullable: false),
                    apple_team_id = table.Column<string>(type: "text", nullable: true),
                    apple_key_id = table.Column<string>(type: "text", nullable: true),
                    native_client_ids = table.Column<string[]>(type: "text[]", nullable: false, defaultValueSql: "'{}'::text[]"),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_oauth_providers", x => new { x.project_id, x.provider });
                    table.CheckConstraint("ck_oauth_providers_apple", "(provider = 'apple') = (apple_team_id IS NOT NULL) AND (apple_team_id IS NULL) = (apple_key_id IS NULL)");
                    table.CheckConstraint("ck_oauth_providers_native_client_ids", "cardinality(native_client_ids) <= 10");
                    table.CheckConstraint("ck_oauth_providers_provider", "provider IN ('google', 'apple')");
                });

            migrationBuilder.CreateTable(
                name: "security_settings",
                schema: "auth",
                columns: table => new
                {
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    overrides = table.Column<string>(type: "jsonb", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_security_settings", x => x.project_id);
                    table.CheckConstraint("ck_security_settings_overrides", "jsonb_typeof(overrides) = 'object'");
                });

            migrationBuilder.CreateTable(
                name: "sign_in_failures",
                schema: "auth",
                columns: table => new
                {
                    email_key = table.Column<string>(type: "text", nullable: false),
                    failures = table.Column<int>(type: "integer", nullable: false),
                    window_started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    locked_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sign_in_failures", x => x.email_key);
                });

            migrationBuilder.CreateTable(
                name: "sign_in_methods",
                schema: "auth",
                columns: table => new
                {
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    password = table.Column<bool>(type: "boolean", nullable: false),
                    magic_link = table.Column<bool>(type: "boolean", nullable: false),
                    passcode = table.Column<bool>(type: "boolean", nullable: false),
                    sign_up = table.Column<bool>(type: "boolean", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sign_in_methods", x => x.project_id);
                });

            migrationBuilder.CreateTable(
                name: "sign_in_tokens",
                schema: "auth",
                columns: table => new
                {
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    email_normalized = table.Column<string>(type: "text", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    email = table.Column<string>(type: "text", nullable: false),
                    token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    create_user = table.Column<bool>(type: "boolean", nullable: false),
                    failed_attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sign_in_tokens", x => new { x.project_id, x.email_normalized, x.kind });
                    table.CheckConstraint("ck_sign_in_tokens_failed_attempts", "failed_attempts BETWEEN 0 AND 5");
                    table.CheckConstraint("ck_sign_in_tokens_kind", "kind IN ('magic_link', 'passcode')");
                    table.CheckConstraint("ck_sign_in_tokens_token_hash", "octet_length(token_hash) = 32");
                });

            migrationBuilder.CreateTable(
                name: "signing_keys",
                schema: "auth",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    algorithm = table.Column<string>(type: "text", nullable: false),
                    public_jwk = table.Column<string>(type: "jsonb", nullable: false),
                    private_key = table.Column<byte[]>(type: "bytea", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    retires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_signing_keys", x => x.id);
                    table.CheckConstraint("ck_signing_keys_algorithm", "algorithm = 'ES256'");
                });

            migrationBuilder.CreateTable(
                name: "used_id_tokens",
                schema: "auth",
                columns: table => new
                {
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    provider = table.Column<string>(type: "text", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_used_id_tokens", x => new { x.project_id, x.token_hash });
                    table.CheckConstraint("ck_used_id_tokens_provider", "provider IN ('google', 'apple')");
                    table.CheckConstraint("ck_used_id_tokens_token_hash", "octet_length(token_hash) = 32");
                });

            migrationBuilder.CreateTable(
                name: "user_sign_in_failures",
                schema: "auth",
                columns: table => new
                {
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    email_key = table.Column<string>(type: "text", nullable: false),
                    failures = table.Column<int>(type: "integer", nullable: false),
                    window_started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    locked_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_sign_in_failures", x => new { x.project_id, x.email_key });
                });

            migrationBuilder.CreateTable(
                name: "users",
                schema: "auth",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    email = table.Column<string>(type: "text", nullable: true),
                    email_normalized = table.Column<string>(type: "text", nullable: true),
                    labels = table.Column<List<string>>(type: "text[]", nullable: false, defaultValueSql: "'{}'"),
                    password_hash = table.Column<string>(type: "text", nullable: true),
                    password_changed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    email_verified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    blocked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_sign_in_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_users", x => x.id);
                    table.CheckConstraint("ck_users_email_normalized", "(email IS NULL) = (email_normalized IS NULL)");
                    table.CheckConstraint("ck_users_labels", "cardinality(labels) <= 20 AND array_position(labels, NULL) IS NULL AND array_to_string(labels, ' ') ~ '^([a-z0-9][a-z0-9_-]{0,35}( |$))*$'");
                    table.CheckConstraint("ck_users_password_changed_at", "(password_hash IS NULL) = (password_changed_at IS NULL)");
                    table.CheckConstraint("ck_users_password_email", "password_hash IS NULL OR email IS NOT NULL");
                });

            migrationBuilder.CreateTable(
                name: "account_password_resets",
                schema: "auth",
                columns: table => new
                {
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    email_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_account_password_resets", x => x.account_id);
                    table.CheckConstraint("ck_account_password_resets_token_hash", "octet_length(token_hash) = 32");
                    table.ForeignKey(
                        name: "fk_account_password_resets_accounts_account_id",
                        column: x => x.account_id,
                        principalSchema: "auth",
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "account_sessions",
                schema: "auth",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    ip = table.Column<IPAddress>(type: "inet", nullable: true),
                    user_agent = table.Column<string>(type: "text", nullable: true),
                    kind = table.Column<string>(type: "text", nullable: false, defaultValue: "console"),
                    client_name = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_account_sessions", x => x.id);
                    table.CheckConstraint("ck_account_sessions_client_name", "(kind = 'cli') = (client_name IS NOT NULL) AND (client_name IS NULL OR char_length(client_name) BETWEEN 1 AND 100)");
                    table.CheckConstraint("ck_account_sessions_kind", "kind IN ('console', 'cli')");
                    table.ForeignKey(
                        name: "fk_account_sessions_accounts_account_id",
                        column: x => x.account_id,
                        principalSchema: "auth",
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "cli_logins",
                schema: "auth",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_code_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    user_code_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: true),
                    client_name = table.Column<string>(type: "text", nullable: false),
                    client_ip = table.Column<IPAddress>(type: "inet", nullable: true),
                    user_agent = table.Column<string>(type: "text", nullable: true),
                    interval_seconds = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_polled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_cli_logins", x => x.id);
                    table.CheckConstraint("ck_cli_logins_client_name", "char_length(client_name) BETWEEN 1 AND 100");
                    table.CheckConstraint("ck_cli_logins_decision", "(status = 'pending') = (account_id IS NULL AND decided_at IS NULL)");
                    table.CheckConstraint("ck_cli_logins_hashes", "octet_length(device_code_hash) = 32 AND octet_length(user_code_hash) = 32");
                    table.CheckConstraint("ck_cli_logins_interval", "interval_seconds BETWEEN 1 AND 60");
                    table.CheckConstraint("ck_cli_logins_status", "status IN ('pending', 'approved', 'denied')");
                    table.ForeignKey(
                        name: "fk_cli_logins_accounts_account_id",
                        column: x => x.account_id,
                        principalSchema: "auth",
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "instance",
                schema: "auth",
                columns: table => new
                {
                    id = table.Column<short>(type: "smallint", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: true),
                    organization_name = table.Column<string>(type: "text", nullable: false),
                    claimed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_instance", x => x.id);
                    table.CheckConstraint("ck_instance_id", "id = 1");
                    table.ForeignKey(
                        name: "fk_instance_accounts_account_id",
                        column: x => x.account_id,
                        principalSchema: "auth",
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "invitations",
                schema: "auth",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    email = table.Column<string>(type: "text", nullable: false),
                    email_normalized = table.Column<string>(type: "text", nullable: false),
                    role = table.Column<string>(type: "text", nullable: false),
                    token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    invited_by = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    email_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_invitations", x => x.id);
                    table.CheckConstraint("ck_invitations_role", "role IN ('admin', 'developer', 'viewer')");
                    table.ForeignKey(
                        name: "fk_invitations_accounts_invited_by",
                        column: x => x.invited_by,
                        principalSchema: "auth",
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "email_tokens",
                schema: "auth",
                columns: table => new
                {
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    email_normalized = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_email_tokens", x => new { x.user_id, x.kind });
                    table.CheckConstraint("ck_email_tokens_kind", "kind IN ('verification', 'password_reset')");
                    table.CheckConstraint("ck_email_tokens_token_hash", "octet_length(token_hash) = 32");
                    table.ForeignKey(
                        name: "fk_email_tokens_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "auth",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_identities",
                schema: "auth",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider = table.Column<string>(type: "text", nullable: false),
                    subject = table.Column<string>(type: "text", nullable: false),
                    email = table.Column<string>(type: "text", nullable: true),
                    email_verified = table.Column<bool>(type: "boolean", nullable: false),
                    name = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_sign_in_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_identities", x => x.id);
                    table.CheckConstraint("ck_user_identities_name", "name IS NULL OR char_length(name) <= 200");
                    table.CheckConstraint("ck_user_identities_provider", "provider IN ('google', 'apple')");
                    table.CheckConstraint("ck_user_identities_subject", "char_length(subject) BETWEEN 1 AND 255");
                    table.ForeignKey(
                        name: "fk_user_identities_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "auth",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "user_sessions",
                schema: "auth",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    refresh_token_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    previous_token_hash = table.Column<byte[]>(type: "bytea", nullable: true),
                    rotated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    grace_token = table.Column<byte[]>(type: "bytea", nullable: true),
                    sign_in_method = table.Column<string>(type: "text", nullable: false),
                    ip = table.Column<IPAddress>(type: "inet", nullable: true),
                    user_agent = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_refreshed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_user_sessions", x => x.id);
                    table.CheckConstraint("ck_user_sessions_previous_token_hash", "previous_token_hash IS NULL OR octet_length(previous_token_hash) = 32");
                    table.CheckConstraint("ck_user_sessions_refresh_token_hash", "octet_length(refresh_token_hash) = 32");
                    table.CheckConstraint("ck_user_sessions_rotated_at", "(previous_token_hash IS NULL) = (rotated_at IS NULL)");
                    table.CheckConstraint("ck_user_sessions_sign_in_method", "sign_in_method IN ('server', 'password', 'magic_link', 'passcode', 'google', 'apple')");
                    table.ForeignKey(
                        name: "fk_user_sessions_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "auth",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_account_password_resets_expires_at",
                schema: "auth",
                table: "account_password_resets",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "ix_account_password_resets_token_hash",
                schema: "auth",
                table: "account_password_resets",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_account_sessions_account_id_kind_created_at",
                schema: "auth",
                table: "account_sessions",
                columns: new[] { "account_id", "kind", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_account_sessions_token_hash",
                schema: "auth",
                table: "account_sessions",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_accounts_email_normalized",
                schema: "auth",
                table: "accounts",
                column: "email_normalized",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_accounts_pending_role",
                schema: "auth",
                table: "accounts",
                column: "pending_role",
                filter: "pending_role IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_cli_logins_account_id",
                schema: "auth",
                table: "cli_logins",
                column: "account_id",
                filter: "account_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_cli_logins_device_code_hash",
                schema: "auth",
                table: "cli_logins",
                column: "device_code_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_cli_logins_expires_at",
                schema: "auth",
                table: "cli_logins",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "ix_cli_logins_pending_client_ip",
                schema: "auth",
                table: "cli_logins",
                column: "client_ip",
                filter: "status = 'pending'");

            migrationBuilder.CreateIndex(
                name: "ix_cli_logins_user_code_hash",
                schema: "auth",
                table: "cli_logins",
                column: "user_code_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_email_tokens_project_id",
                schema: "auth",
                table: "email_tokens",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_email_tokens_token_hash",
                schema: "auth",
                table: "email_tokens",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_instance_account_id",
                schema: "auth",
                table: "instance",
                column: "account_id");

            migrationBuilder.CreateIndex(
                name: "ix_invitations_email_id",
                schema: "auth",
                table: "invitations",
                column: "email_id",
                filter: "email_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_invitations_email_normalized",
                schema: "auth",
                table: "invitations",
                column: "email_normalized",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_invitations_expires_at",
                schema: "auth",
                table: "invitations",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "ix_invitations_invited_by",
                schema: "auth",
                table: "invitations",
                column: "invited_by");

            migrationBuilder.CreateIndex(
                name: "ix_invitations_token_hash",
                schema: "auth",
                table: "invitations",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_oauth_flows_code_hash",
                schema: "auth",
                table: "oauth_flows",
                column: "code_hash",
                unique: true,
                filter: "code_hash IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_oauth_flows_expires_at",
                schema: "auth",
                table: "oauth_flows",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "ix_oauth_flows_project_id",
                schema: "auth",
                table: "oauth_flows",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_sign_in_tokens_expires_at",
                schema: "auth",
                table: "sign_in_tokens",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "ix_sign_in_tokens_token_hash",
                schema: "auth",
                table: "sign_in_tokens",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_signing_keys_project_id",
                schema: "auth",
                table: "signing_keys",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_signing_keys_project_id_current",
                schema: "auth",
                table: "signing_keys",
                column: "project_id",
                unique: true,
                filter: "retires_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_used_id_tokens_expires_at",
                schema: "auth",
                table: "used_id_tokens",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "ix_user_identities_project_id_provider_subject",
                schema: "auth",
                table: "user_identities",
                columns: new[] { "project_id", "provider", "subject" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_user_identities_user_id_provider",
                schema: "auth",
                table: "user_identities",
                columns: new[] { "user_id", "provider" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_user_sessions_expires_at",
                schema: "auth",
                table: "user_sessions",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "ix_user_sessions_last_refreshed_at",
                schema: "auth",
                table: "user_sessions",
                column: "last_refreshed_at");

            migrationBuilder.CreateIndex(
                name: "ix_user_sessions_previous_token_hash",
                schema: "auth",
                table: "user_sessions",
                column: "previous_token_hash",
                unique: true,
                filter: "previous_token_hash IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_user_sessions_project_id_user_id",
                schema: "auth",
                table: "user_sessions",
                columns: new[] { "project_id", "user_id" });

            migrationBuilder.CreateIndex(
                name: "ix_user_sessions_refresh_token_hash",
                schema: "auth",
                table: "user_sessions",
                column: "refresh_token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_user_sessions_user_id",
                schema: "auth",
                table: "user_sessions",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "ix_user_sign_in_failures_window_started_at",
                schema: "auth",
                table: "user_sign_in_failures",
                column: "window_started_at");

            migrationBuilder.CreateIndex(
                name: "ix_users_project_created",
                schema: "auth",
                table: "users",
                columns: new[] { "project_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_users_project_id_email_normalized",
                schema: "auth",
                table: "users",
                columns: new[] { "project_id", "email_normalized" },
                unique: true,
                filter: "email_normalized IS NOT NULL");

            // Spec 0012, 0016, 0018, 0021, 0022, 0025, 0026 and 0027: a signing key, a user, a session, an email token, a
            // throttle row, a sign in token, an OAuth provider, an OAuth flow, an identity, a used ID token, the security
            // settings and the sign in methods belong to one project, so each table takes the project wall. Each has an
            // index that leads with project_id.
            migrationBuilder.EnableProjectWall("auth", "signing_keys");
            migrationBuilder.EnableProjectWall("auth", "users");
            migrationBuilder.EnableProjectWall("auth", "user_sessions");
            migrationBuilder.EnableProjectWall("auth", "email_tokens");
            migrationBuilder.EnableProjectWall("auth", "user_sign_in_failures");
            migrationBuilder.EnableProjectWall("auth", "sign_in_tokens");
            migrationBuilder.EnableProjectWall("auth", "oauth_providers");
            migrationBuilder.EnableProjectWall("auth", "oauth_flows");
            migrationBuilder.EnableProjectWall("auth", "user_identities");
            migrationBuilder.EnableProjectWall("auth", "used_id_tokens");
            migrationBuilder.EnableProjectWall("auth", "security_settings");
            migrationBuilder.EnableProjectWall("auth", "sign_in_methods");

            // Spec 0016: the one read of sessions across projects, by the hash of a real refresh token only. Runs as its
            // owner, which passes the wall, and answers only IDs and which hash matched.
            migrationBuilder.Sql("""
                CREATE FUNCTION auth.find_user_session(p_token_hash bytea)
                  RETURNS TABLE (id uuid, project_id uuid, user_id uuid, matched text)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT s.id, s.project_id, s.user_id, 'current' FROM auth.user_sessions s WHERE s.refresh_token_hash = p_token_hash
                  UNION ALL
                  SELECT s.id, s.project_id, s.user_id, 'previous' FROM auth.user_sessions s WHERE s.previous_token_hash = p_token_hash
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION auth.find_user_session(bytea) FROM PUBLIC;");

            // Spec 0022: the OAuth callback carries no project header, so it finds its flow's project and provider by the
            // hash of a real state only. Runs as its owner, which passes the wall, and answers nothing else.
            migrationBuilder.Sql("""
                CREATE FUNCTION auth.find_oauth_flow(p_state_hash bytea)
                  RETURNS TABLE (project_id uuid, provider text)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT f.project_id, f.provider FROM auth.oauth_flows f WHERE f.state_hash = p_state_hash
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION auth.find_oauth_flow(bytea) FROM PUBLIC;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION auth.find_oauth_flow(bytea);");
            migrationBuilder.Sql("DROP FUNCTION auth.find_user_session(bytea);");

            migrationBuilder.DropTable(
                name: "account_password_resets",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "account_sessions",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "cli_logins",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "email_tokens",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "instance",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "invitations",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "oauth_flows",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "oauth_providers",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "security_settings",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "sign_in_failures",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "sign_in_methods",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "sign_in_tokens",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "signing_keys",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "used_id_tokens",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "user_identities",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "user_sessions",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "user_sign_in_failures",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "accounts",
                schema: "auth");

            migrationBuilder.DropTable(
                name: "users",
                schema: "auth");
        }
    }
}
