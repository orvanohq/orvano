using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orvano.Modules.Sites.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class DeploymentsProjectIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_deployments_project_id",
                schema: "sites",
                table: "deployments",
                column: "project_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_deployments_project_id",
                schema: "sites",
                table: "deployments");
        }
    }
}
