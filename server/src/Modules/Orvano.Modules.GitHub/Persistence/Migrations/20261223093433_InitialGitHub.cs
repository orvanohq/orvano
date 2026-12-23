using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orvano.Modules.GitHub.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InitialGitHub : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "github");

            migrationBuilder.CreateTable(
                name: "app",
                schema: "github",
                columns: table => new
                {
                    id = table.Column<short>(type: "smallint", nullable: false, defaultValue: (short)1),
                    app_id = table.Column<long>(type: "bigint", nullable: false),
                    slug = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    owner = table.Column<string>(type: "text", nullable: false),
                    owner_type = table.Column<string>(type: "text", nullable: false),
                    html_url = table.Column<string>(type: "text", nullable: false),
                    client_id = table.Column<string>(type: "text", nullable: false),
                    private_key = table.Column<byte[]>(type: "bytea", nullable: false),
                    webhook_secret = table.Column<byte[]>(type: "bytea", nullable: false),
                    client_secret = table.Column<byte[]>(type: "bytea", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_app", x => x.id);
                    table.CheckConstraint("ck_app_app_id", "app_id > 0");
                    table.CheckConstraint("ck_app_owner_type", "owner_type IN ('user', 'organization')");
                    table.CheckConstraint("ck_app_singleton", "id = 1");
                });

            migrationBuilder.CreateTable(
                name: "deliveries",
                schema: "github",
                columns: table => new
                {
                    delivery_id = table.Column<Guid>(type: "uuid", nullable: false),
                    @event = table.Column<string>(name: "event", type: "text", nullable: false),
                    body_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_deliveries", x => x.delivery_id);
                    table.CheckConstraint("ck_deliveries_body_hash", "octet_length(body_hash) = 32");
                    table.CheckConstraint("ck_deliveries_event", "event ~ '^[a-z_]{1,64}$'");
                });

            migrationBuilder.CreateTable(
                name: "manifest_flows",
                schema: "github",
                columns: table => new
                {
                    state_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    nonce_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner = table.Column<string>(type: "text", nullable: false),
                    organization = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_manifest_flows", x => x.state_hash);
                    table.CheckConstraint("ck_manifest_flows_hashes", "octet_length(state_hash) = 32 AND octet_length(nonce_hash) = 32");
                    table.CheckConstraint("ck_manifest_flows_owner", "owner IN ('user', 'organization') AND (owner = 'organization') = (organization IS NOT NULL)");
                });

            migrationBuilder.CreateIndex(
                name: "ix_deliveries_received_at",
                schema: "github",
                table: "deliveries",
                column: "received_at");

            migrationBuilder.CreateIndex(
                name: "ux_deliveries_body_hash",
                schema: "github",
                table: "deliveries",
                column: "body_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_manifest_flows_expires_at",
                schema: "github",
                table: "manifest_flows",
                column: "expires_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "app",
                schema: "github");

            migrationBuilder.DropTable(
                name: "deliveries",
                schema: "github");

            migrationBuilder.DropTable(
                name: "manifest_flows",
                schema: "github");
        }
    }
}
