using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Orvano.Infrastructure.Database;

#nullable disable

namespace Orvano.Modules.Webhooks.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InitialWebhooks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "webhooks");

            migrationBuilder.CreateTable(
                name: "endpoints",
                schema: "webhooks",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    url = table.Column<string>(type: "text", nullable: false),
                    events = table.Column<string[]>(type: "text[]", nullable: false),
                    description = table.Column<string>(type: "text", nullable: true),
                    enabled = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    secret = table.Column<byte[]>(type: "bytea", nullable: false),
                    previous_secret = table.Column<byte[]>(type: "bytea", nullable: true),
                    previous_secret_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    secret_rotated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    disabled_reason = table.Column<string>(type: "text", nullable: true),
                    disabled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    disabled_notified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    failing_since = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    health_reset_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    dispatch_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    dispatch_token = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_endpoints", x => x.id);
                    table.CheckConstraint("ck_endpoints_description", "description IS NULL OR char_length(description) BETWEEN 1 AND 200");
                    table.CheckConstraint("ck_endpoints_disabled_reason", "disabled_reason IS NULL OR (disabled_reason = 'failing' AND NOT enabled AND disabled_at IS NOT NULL)");
                    table.CheckConstraint("ck_endpoints_dispatch", "(dispatch_until IS NULL) = (dispatch_token IS NULL)");
                    table.CheckConstraint("ck_endpoints_events", "cardinality(events) BETWEEN 1 AND 50");
                    table.CheckConstraint("ck_endpoints_previous_secret", "(previous_secret IS NULL) = (previous_secret_expires_at IS NULL)");
                    table.CheckConstraint("ck_endpoints_url", "char_length(url) BETWEEN 1 AND 2048");
                });

            migrationBuilder.CreateTable(
                name: "messages",
                schema: "webhooks",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    endpoint_id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_id = table.Column<Guid>(type: "uuid", nullable: false),
                    event_type = table.Column<string>(type: "text", nullable: false),
                    body = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    response_status = table.Column<int>(type: "integer", nullable: true),
                    error = table.Column<string>(type: "text", nullable: true),
                    duration_ms = table.Column<int>(type: "integer", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    test = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    attempt_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    next_trigger = table.Column<string>(type: "text", nullable: true),
                    sending_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_messages", x => x.id);
                    table.CheckConstraint("ck_messages_attempt_count", "attempt_count BETWEEN 0 AND 20");
                    table.CheckConstraint("ck_messages_error", "error IS NULL OR error IN ('address_not_allowed', 'dns_failed', 'connect_failed', 'tls_failed', 'timeout', 'redirect', 'http_status', 'secret_unavailable', 'endpoint_disabled', 'backlog', 'internal')");
                    table.CheckConstraint("ck_messages_final", "(status IN ('pending', 'retrying')) = (completed_at IS NULL)");
                    table.CheckConstraint("ck_messages_next_trigger", "next_trigger IS NULL OR next_trigger IN ('first', 'retry', 'replay')");
                    table.CheckConstraint("ck_messages_open", "(status IN ('pending', 'retrying')) = (next_attempt_at IS NOT NULL) AND (status IN ('pending', 'retrying')) = (next_trigger IS NOT NULL)");
                    table.CheckConstraint("ck_messages_response_status", "response_status IS NULL OR response_status BETWEEN 100 AND 999");
                    table.CheckConstraint("ck_messages_status", "status IN ('pending', 'retrying', 'succeeded', 'failed', 'canceled')");
                    table.ForeignKey(
                        name: "fk_messages_endpoints_endpoint_id",
                        column: x => x.endpoint_id,
                        principalSchema: "webhooks",
                        principalTable: "endpoints",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "attempts",
                schema: "webhooks",
                columns: table => new
                {
                    message_id = table.Column<Guid>(type: "uuid", nullable: false),
                    number = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    trigger = table.Column<string>(type: "text", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    duration_ms = table.Column<int>(type: "integer", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    response_status = table.Column<int>(type: "integer", nullable: true),
                    error = table.Column<string>(type: "text", nullable: true),
                    request_url = table.Column<string>(type: "text", nullable: false),
                    request_headers = table.Column<string>(type: "jsonb", nullable: false),
                    response_headers = table.Column<string>(type: "jsonb", nullable: true),
                    response_body = table.Column<string>(type: "text", nullable: true),
                    response_truncated = table.Column<bool>(type: "boolean", nullable: false),
                    response_withheld = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_attempts", x => new { x.message_id, x.number });
                    table.CheckConstraint("ck_attempts_error", "error IS NULL OR error IN ('address_not_allowed', 'dns_failed', 'connect_failed', 'tls_failed', 'timeout', 'redirect', 'http_status', 'secret_unavailable')");
                    table.CheckConstraint("ck_attempts_number", "number BETWEEN 1 AND 20");
                    table.CheckConstraint("ck_attempts_response_body", "response_body IS NULL OR char_length(response_body) <= 4096");
                    table.CheckConstraint("ck_attempts_response_status", "response_status IS NULL OR response_status BETWEEN 100 AND 999");
                    table.CheckConstraint("ck_attempts_status", "status IN ('succeeded', 'failed')");
                    table.CheckConstraint("ck_attempts_trigger", "trigger IN ('first', 'retry', 'replay')");
                    table.CheckConstraint("ck_attempts_withheld", "NOT response_withheld OR (response_headers IS NULL AND response_body IS NULL)");
                    table.ForeignKey(
                        name: "fk_attempts_messages_message_id",
                        column: x => x.message_id,
                        principalSchema: "webhooks",
                        principalTable: "messages",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_attempts_project_id",
                schema: "webhooks",
                table: "attempts",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_endpoints_project_id_created_at_id",
                schema: "webhooks",
                table: "endpoints",
                columns: new[] { "project_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_messages_completed_at",
                schema: "webhooks",
                table: "messages",
                column: "completed_at",
                filter: "status IN ('succeeded', 'failed', 'canceled')");

            migrationBuilder.CreateIndex(
                name: "ix_messages_endpoint_id_created_at_id",
                schema: "webhooks",
                table: "messages",
                columns: new[] { "endpoint_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_messages_open",
                schema: "webhooks",
                table: "messages",
                columns: new[] { "endpoint_id", "next_attempt_at" },
                filter: "status IN ('pending', 'retrying')");

            migrationBuilder.CreateIndex(
                name: "ix_messages_project_id",
                schema: "webhooks",
                table: "messages",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ix_messages_tests",
                schema: "webhooks",
                table: "messages",
                columns: new[] { "endpoint_id", "created_at" },
                filter: "test");

            migrationBuilder.CreateIndex(
                name: "ux_messages_endpoint_id_event_id",
                schema: "webhooks",
                table: "messages",
                columns: new[] { "endpoint_id", "event_id" },
                unique: true);

            // Spec 0057 and spec 0058: endpoints, messages and attempts sit behind the project wall; each has an index that leads with project_id.
            migrationBuilder.EnableProjectWall("webhooks", "endpoints");
            migrationBuilder.EnableProjectWall("webhooks", "messages");
            migrationBuilder.EnableProjectWall("webhooks", "attempts");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "attempts",
                schema: "webhooks");

            migrationBuilder.DropTable(
                name: "messages",
                schema: "webhooks");

            migrationBuilder.DropTable(
                name: "endpoints",
                schema: "webhooks");
        }
    }
}
