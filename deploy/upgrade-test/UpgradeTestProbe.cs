// The upgrade test's probe migration (spec 0095, AC-20). deploy/upgrade-test.sh copies this file into the Backups
// module's Persistence/Migrations folder for the second build only and removes it again, so the newer test version
// has one migration the older one lacks and the upgrade has a real migration to apply. It never ships.
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orvano.Modules.Backups.Persistence.Migrations
{
    /// <summary>A table only the newer test build knows; a rollback restores the database from before it.</summary>
    [DbContext(typeof(BackupsDbContext))]
    [Migration("20991231000000_UpgradeTestProbe")]
    internal sealed class UpgradeTestProbe : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("CREATE TABLE backups.upgrade_test_probe (id integer PRIMARY KEY)");

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("DROP TABLE backups.upgrade_test_probe");
    }
}
