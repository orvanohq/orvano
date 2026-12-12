using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Orvano.Infrastructure.Database;

#nullable disable

namespace Orvano.Modules.Email.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InitialEmail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "email");

            migrationBuilder.CreateTable(
                name: "account_messages",
                schema: "email",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    to_address = table.Column<string>(type: "text", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: true),
                    invitation_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    error = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_account_messages", x => x.id);
                    table.CheckConstraint("ck_account_messages_attempts", "attempts >= 0");
                    table.CheckConstraint("ck_account_messages_error", "error IS NULL OR char_length(error) <= 1000");
                    table.CheckConstraint("ck_account_messages_kind", "kind IN ('invitation', 'password_reset', 'webhook_disabled')");
                    table.CheckConstraint("ck_account_messages_sent_at", "(status = 'sent') = (sent_at IS NOT NULL)");
                    table.CheckConstraint("ck_account_messages_status", "status IN ('queued', 'sent', 'failed')");
                });

            migrationBuilder.CreateTable(
                name: "auth_templates",
                schema: "email",
                columns: table => new
                {
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    subject = table.Column<string>(type: "text", nullable: false),
                    html = table.Column<string>(type: "text", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_auth_templates", x => new { x.project_id, x.kind });
                    table.CheckConstraint("ck_auth_templates_html", "char_length(html) BETWEEN 1 AND 100000");
                    table.CheckConstraint("ck_auth_templates_kind", "kind IN ('verification', 'magic_link', 'passcode', 'password_reset')");
                    table.CheckConstraint("ck_auth_templates_subject", "char_length(subject) BETWEEN 1 AND 200");
                    table.CheckConstraint("ck_auth_templates_text", "char_length(text) BETWEEN 1 AND 50000");
                });

            migrationBuilder.CreateTable(
                name: "project_smtp_settings",
                schema: "email",
                columns: table => new
                {
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    host = table.Column<string>(type: "text", nullable: false),
                    port = table.Column<int>(type: "integer", nullable: false),
                    security = table.Column<string>(type: "text", nullable: false),
                    username = table.Column<string>(type: "text", nullable: true),
                    password = table.Column<byte[]>(type: "bytea", nullable: true),
                    from_address = table.Column<string>(type: "text", nullable: false),
                    from_name = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_project_smtp_settings", x => x.project_id);
                    table.CheckConstraint("ck_project_smtp_settings_credentials_pair", "(username IS NULL) = (password IS NULL)");
                    table.CheckConstraint("ck_project_smtp_settings_from_name", "from_name IS NULL OR char_length(from_name) BETWEEN 1 AND 100");
                    table.CheckConstraint("ck_project_smtp_settings_host", "char_length(host) BETWEEN 1 AND 253");
                    table.CheckConstraint("ck_project_smtp_settings_no_clear_credentials", "security <> 'none' OR username IS NULL");
                    table.CheckConstraint("ck_project_smtp_settings_port", "port BETWEEN 1 AND 65535");
                    table.CheckConstraint("ck_project_smtp_settings_security", "security IN ('none', 'starttls', 'tls')");
                    table.CheckConstraint("ck_project_smtp_settings_username", "username IS NULL OR char_length(username) BETWEEN 1 AND 256");
                });

            migrationBuilder.CreateTable(
                name: "smtp_settings",
                schema: "email",
                columns: table => new
                {
                    singleton = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    host = table.Column<string>(type: "text", nullable: false),
                    port = table.Column<int>(type: "integer", nullable: false),
                    security = table.Column<string>(type: "text", nullable: false),
                    username = table.Column<string>(type: "text", nullable: true),
                    password = table.Column<byte[]>(type: "bytea", nullable: true),
                    from_address = table.Column<string>(type: "text", nullable: false),
                    from_name = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_smtp_settings", x => x.singleton);
                    table.CheckConstraint("ck_smtp_settings_credentials_pair", "(username IS NULL) = (password IS NULL)");
                    table.CheckConstraint("ck_smtp_settings_from_name", "from_name IS NULL OR char_length(from_name) BETWEEN 1 AND 100");
                    table.CheckConstraint("ck_smtp_settings_host", "char_length(host) BETWEEN 1 AND 253");
                    table.CheckConstraint("ck_smtp_settings_no_clear_credentials", "security <> 'none' OR username IS NULL");
                    table.CheckConstraint("ck_smtp_settings_port", "port BETWEEN 1 AND 65535");
                    table.CheckConstraint("ck_smtp_settings_security", "security IN ('none', 'starttls', 'tls')");
                    table.CheckConstraint("ck_smtp_settings_singleton", "singleton");
                    table.CheckConstraint("ck_smtp_settings_username", "username IS NULL OR char_length(username) BETWEEN 1 AND 256");
                });

            migrationBuilder.CreateTable(
                name: "templates",
                schema: "email",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    description = table.Column<string>(type: "text", nullable: true),
                    subject = table.Column<string>(type: "text", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    html = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_templates", x => x.id);
                    table.CheckConstraint("ck_templates_description", "description IS NULL OR char_length(description) <= 500");
                    table.CheckConstraint("ck_templates_html", "html IS NULL OR char_length(html) BETWEEN 1 AND 100000");
                    table.CheckConstraint("ck_templates_key", "key ~ '^[a-z0-9][a-z0-9_-]{0,62}$'");
                    table.CheckConstraint("ck_templates_name", "char_length(name) BETWEEN 1 AND 100");
                    table.CheckConstraint("ck_templates_subject", "char_length(subject) BETWEEN 1 AND 200");
                    table.CheckConstraint("ck_templates_text", "char_length(text) BETWEEN 1 AND 50000");
                });

            migrationBuilder.CreateTable(
                name: "topics",
                schema: "email",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    key = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    description = table.Column<string>(type: "text", nullable: true),
                    self_service = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_topics", x => x.id);
                    table.CheckConstraint("ck_topics_description", "description IS NULL OR char_length(description) <= 500");
                    table.CheckConstraint("ck_topics_key", "key ~ '^[a-z0-9][a-z0-9_-]{0,62}$'");
                    table.CheckConstraint("ck_topics_name", "char_length(name) BETWEEN 1 AND 100");
                });

            migrationBuilder.CreateTable(
                name: "sends",
                schema: "email",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    topic_id = table.Column<Guid>(type: "uuid", nullable: true),
                    topic_key = table.Column<string>(type: "text", nullable: true),
                    user_ids = table.Column<Guid[]>(type: "uuid[]", nullable: true),
                    subject = table.Column<string>(type: "text", nullable: false),
                    text = table.Column<string>(type: "text", nullable: false),
                    html = table.Column<string>(type: "text", nullable: true),
                    reply_to = table.Column<string>(type: "text", nullable: true),
                    estimated = table.Column<int>(type: "integer", nullable: false),
                    expanded = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    expanded_through = table.Column<Guid>(type: "uuid", nullable: true),
                    skipped = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    error = table.Column<string>(type: "text", nullable: true),
                    template_key = table.Column<string>(type: "text", nullable: true),
                    variables = table.Column<string>(type: "jsonb", nullable: true),
                    send_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    dispatched_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    canceled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_by_type = table.Column<string>(type: "text", nullable: false),
                    created_by_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_sends", x => x.id);
                    table.CheckConstraint("ck_sends_counts", "estimated >= 0 AND skipped >= 0");
                    table.CheckConstraint("ck_sends_created_by_type", "created_by_type IN ('api_key', 'account', 'function')");
                    table.CheckConstraint("ck_sends_dispatch_or_cancel", "NOT (dispatched_at IS NOT NULL AND canceled_at IS NOT NULL)");
                    table.CheckConstraint("ck_sends_error", "error IS NULL OR char_length(error) <= 1000");
                    table.CheckConstraint("ck_sends_html", "html IS NULL OR char_length(html) BETWEEN 1 AND 100000");
                    table.CheckConstraint("ck_sends_subject", "char_length(subject) BETWEEN 1 AND 200");
                    table.CheckConstraint("ck_sends_target", "(topic_key IS NULL) = (user_ids IS NOT NULL)");
                    table.CheckConstraint("ck_sends_template_key", "template_key IS NULL OR template_key ~ '^[a-z0-9][a-z0-9_-]{0,62}$'");
                    table.CheckConstraint("ck_sends_text", "char_length(text) BETWEEN 1 AND 50000");
                    table.CheckConstraint("ck_sends_user_ids", "user_ids IS NULL OR cardinality(user_ids) BETWEEN 1 AND 500");
                    table.CheckConstraint("ck_sends_variables", "variables IS NULL OR jsonb_typeof(variables) = 'object'");
                    table.ForeignKey(
                        name: "fk_sends_topics_topic_id",
                        column: x => x.topic_id,
                        principalSchema: "email",
                        principalTable: "topics",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "topic_subscriptions",
                schema: "email",
                columns: table => new
                {
                    topic_id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    changed_by = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_topic_subscriptions", x => new { x.topic_id, x.user_id });
                    table.CheckConstraint("ck_topic_subscriptions_changed_by", "changed_by IN ('user', 'link', 'server', 'console')");
                    table.CheckConstraint("ck_topic_subscriptions_state", "state IN ('subscribed', 'opted_out')");
                    table.ForeignKey(
                        name: "fk_topic_subscriptions_topics_topic_id",
                        column: x => x.topic_id,
                        principalSchema: "email",
                        principalTable: "topics",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "messages",
                schema: "email",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    to_address = table.Column<string>(type: "text", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    error = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    send_id = table.Column<Guid>(type: "uuid", nullable: true),
                    topic_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_messages", x => x.id);
                    table.CheckConstraint("ck_messages_attempts", "attempts >= 0");
                    table.CheckConstraint("ck_messages_error", "error IS NULL OR char_length(error) <= 1000");
                    table.CheckConstraint("ck_messages_kind", "kind IN ('verification', 'magic_link', 'passcode', 'password_reset', 'send')");
                    table.CheckConstraint("ck_messages_send_id", "(kind = 'send') = (send_id IS NOT NULL)");
                    table.CheckConstraint("ck_messages_sent_at", "(status = 'sent') = (sent_at IS NOT NULL)");
                    table.CheckConstraint("ck_messages_status", "status IN ('queued', 'sent', 'failed', 'skipped')");
                    table.ForeignKey(
                        name: "fk_messages_sends_send_id",
                        column: x => x.send_id,
                        principalSchema: "email",
                        principalTable: "sends",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_account_messages_created_at_id",
                schema: "email",
                table: "account_messages",
                columns: new[] { "created_at", "id" },
                descending: new bool[0]);

            migrationBuilder.CreateIndex(
                name: "ix_messages_created_at",
                schema: "email",
                table: "messages",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_messages_project_id_created_at_id",
                schema: "email",
                table: "messages",
                columns: new[] { "project_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ux_messages_send_id_user_id",
                schema: "email",
                table: "messages",
                columns: new[] { "send_id", "user_id" },
                unique: true,
                filter: "send_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_sends_project_id_created_at_id",
                schema: "email",
                table: "sends",
                columns: new[] { "project_id", "created_at", "id" },
                descending: new[] { false, true, true });

            migrationBuilder.CreateIndex(
                name: "ix_sends_project_id_send_at",
                schema: "email",
                table: "sends",
                columns: new[] { "project_id", "send_at" });

            migrationBuilder.CreateIndex(
                name: "ix_sends_send_at",
                schema: "email",
                table: "sends",
                column: "send_at");

            migrationBuilder.CreateIndex(
                name: "ix_sends_topic_id",
                schema: "email",
                table: "sends",
                column: "topic_id");

            migrationBuilder.CreateIndex(
                name: "ux_templates_project_id_key",
                schema: "email",
                table: "templates",
                columns: new[] { "project_id", "key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_topic_subscriptions_project_id_user_id",
                schema: "email",
                table: "topic_subscriptions",
                columns: new[] { "project_id", "user_id" });

            migrationBuilder.CreateIndex(
                name: "ix_topic_subscriptions_subscribed",
                schema: "email",
                table: "topic_subscriptions",
                columns: new[] { "topic_id", "user_id" },
                filter: "state = 'subscribed'");

            migrationBuilder.CreateIndex(
                name: "ux_topics_project_id_key",
                schema: "email",
                table: "topics",
                columns: new[] { "project_id", "key" },
                unique: true);

            // Spec 0017: a template and an email record belong to one project, so both tables take the project wall.
            // Each has an index that leads with project_id (the primary key, and the list index).
            // Spec 0024: account_messages is instance data with no project_id, so it takes no wall.
            // Spec 0054: topics, subscriptions, sends and project SMTP settings belong to one project too.
            // Spec 0056: app templates belong to one project too (the unique key index leads with project_id).
            migrationBuilder.EnableProjectWall("email", "auth_templates");
            migrationBuilder.EnableProjectWall("email", "messages");
            migrationBuilder.EnableProjectWall("email", "topics");
            migrationBuilder.EnableProjectWall("email", "topic_subscriptions");
            migrationBuilder.EnableProjectWall("email", "sends");
            migrationBuilder.EnableProjectWall("email", "project_smtp_settings");
            migrationBuilder.EnableProjectWall("email", "templates");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "account_messages",
                schema: "email");

            migrationBuilder.DropTable(
                name: "auth_templates",
                schema: "email");

            migrationBuilder.DropTable(
                name: "messages",
                schema: "email");

            migrationBuilder.DropTable(
                name: "project_smtp_settings",
                schema: "email");

            migrationBuilder.DropTable(
                name: "smtp_settings",
                schema: "email");

            migrationBuilder.DropTable(
                name: "templates",
                schema: "email");

            migrationBuilder.DropTable(
                name: "topic_subscriptions",
                schema: "email");

            migrationBuilder.DropTable(
                name: "sends",
                schema: "email");

            migrationBuilder.DropTable(
                name: "topics",
                schema: "email");
        }
    }
}
