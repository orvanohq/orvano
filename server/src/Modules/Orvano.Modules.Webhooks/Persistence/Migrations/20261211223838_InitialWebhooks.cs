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
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_endpoints", x => x.id);
                    table.CheckConstraint("ck_endpoints_description", "description IS NULL OR char_length(description) BETWEEN 1 AND 200");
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
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_messages", x => x.id);
                    table.CheckConstraint("ck_messages_error", "error IS NULL OR error IN ('address_not_allowed', 'dns_failed', 'connect_failed', 'tls_failed', 'timeout', 'redirect', 'http_status', 'secret_unavailable', 'endpoint_disabled', 'backlog', 'internal')");
                    table.CheckConstraint("ck_messages_final", "(status = 'pending') = (completed_at IS NULL)");
                    table.CheckConstraint("ck_messages_response_status", "response_status IS NULL OR response_status BETWEEN 100 AND 999");
                    table.CheckConstraint("ck_messages_status", "status IN ('pending', 'succeeded', 'failed', 'canceled')");
                    table.ForeignKey(
                        name: "fk_messages_endpoints_endpoint_id",
                        column: x => x.endpoint_id,
                        principalSchema: "webhooks",
                        principalTable: "endpoints",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_endpoints_project_id_created_at_id",
                schema: "webhooks",
                table: "endpoints",
                columns: new[] { "project_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_messages_created_at",
                schema: "webhooks",
                table: "messages",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_messages_endpoint_id_created_at_id",
                schema: "webhooks",
                table: "messages",
                columns: new[] { "endpoint_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_messages_pending",
                schema: "webhooks",
                table: "messages",
                columns: new[] { "endpoint_id", "created_at" },
                filter: "status = 'pending'");

            migrationBuilder.CreateIndex(
                name: "ix_messages_project_id",
                schema: "webhooks",
                table: "messages",
                column: "project_id");

            migrationBuilder.CreateIndex(
                name: "ux_messages_endpoint_id_event_id",
                schema: "webhooks",
                table: "messages",
                columns: new[] { "endpoint_id", "event_id" },
                unique: true);

            // Spec 0057: endpoints and messages sit behind the project wall; each has an index that leads with project_id.
            migrationBuilder.EnableProjectWall("webhooks", "endpoints");
            migrationBuilder.EnableProjectWall("webhooks", "messages");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "messages",
                schema: "webhooks");

            migrationBuilder.DropTable(
                name: "endpoints",
                schema: "webhooks");
        }
    }
}
