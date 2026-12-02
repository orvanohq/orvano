using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Orvano.Infrastructure.Database;

#nullable disable

namespace Orvano.Modules.Projects.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InitialProjects : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "projects");

            migrationBuilder.CreateTable(
                name: "organizations",
                schema: "projects",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    slug = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_organizations", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "platforms",
                schema: "projects",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    type = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    identifier = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_platforms", x => x.id);
                    table.CheckConstraint("ck_platforms_type", "type IN ('web', 'ios', 'android')");
                });

            migrationBuilder.CreateTable(
                name: "members",
                schema: "projects",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    role = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_members", x => x.id);
                    table.CheckConstraint("ck_members_role", "role IN ('admin', 'developer', 'viewer')");
                    table.ForeignKey(
                        name: "fk_members_organizations_organization_id",
                        column: x => x.organization_id,
                        principalSchema: "projects",
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "projects",
                schema: "projects",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_projects", x => x.id);
                    table.ForeignKey(
                        name: "fk_projects_organizations_organization_id",
                        column: x => x.organization_id,
                        principalSchema: "projects",
                        principalTable: "organizations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_members_account_id",
                schema: "projects",
                table: "members",
                column: "account_id");

            migrationBuilder.CreateIndex(
                name: "ix_members_organization_id_account_id",
                schema: "projects",
                table: "members",
                columns: new[] { "organization_id", "account_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_organizations_slug",
                schema: "projects",
                table: "organizations",
                column: "slug",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_projects_organization_id",
                schema: "projects",
                table: "projects",
                column: "organization_id");

            // EF Core cannot model an expression index, so it does not track this one (spec 0005).
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX ix_projects_organization_id_lower_name ON projects.projects (organization_id, lower(name));");

            // Spec 0012: platforms. The key to projects is hand written so EF Core adds no second index on project_id;
            // the unique expression index leads with project_id and serves the project wall.
            migrationBuilder.Sql(
                "ALTER TABLE projects.platforms ADD CONSTRAINT fk_platforms_projects_project_id FOREIGN KEY (project_id) REFERENCES projects.projects (id) ON DELETE RESTRICT;");
            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX ix_platforms_project_id_type_lower_identifier ON projects.platforms (project_id, type, lower(identifier));");
            migrationBuilder.EnableProjectWall("projects", "platforms");

            // The one read across projects: web origins only, for CORS. Runs as its owner, which passes the wall.
            migrationBuilder.Sql("""
                CREATE FUNCTION projects.list_web_origins() RETURNS TABLE (project_id uuid, identifier text)
                  LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog AS $$
                  SELECT p.project_id, p.identifier FROM projects.platforms p WHERE p.type = 'web'
                $$;
                """);
            migrationBuilder.Sql("REVOKE ALL ON FUNCTION projects.list_web_origins() FROM PUBLIC;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION projects.list_web_origins();");
            migrationBuilder.Sql("DROP INDEX projects.ix_platforms_project_id_type_lower_identifier;");
            migrationBuilder.Sql("DROP INDEX projects.ix_projects_organization_id_lower_name;");

            migrationBuilder.DropTable(
                name: "members",
                schema: "projects");

            migrationBuilder.DropTable(
                name: "platforms",
                schema: "projects");

            migrationBuilder.DropTable(
                name: "projects",
                schema: "projects");

            migrationBuilder.DropTable(
                name: "organizations",
                schema: "projects");
        }
    }
}
