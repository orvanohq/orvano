using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orvano.Infrastructure.Core.Migrations
{
    /// <inheritdoc />
    internal partial class AddDryRunWall : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Spec 0006, the dry run backstop: a transaction that wrote an outbox event during a dry run cannot commit.
            // The WHEN test runs at insert time, so a normal insert queues nothing; a rollback never reaches the trigger.
            migrationBuilder.Sql("""
                CREATE FUNCTION core.refuse_dry_run_commit() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                  RAISE EXCEPTION 'a dry run tried to commit' USING ERRCODE = 'OR002';
                END $$;

                CREATE CONSTRAINT TRIGGER outbox_events_dry_run_wall
                  AFTER INSERT ON core.outbox_events
                  DEFERRABLE INITIALLY DEFERRED
                  FOR EACH ROW
                  WHEN (current_setting('orvano.dry_run', true) = 'on')
                  EXECUTE FUNCTION core.refuse_dry_run_commit();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER outbox_events_dry_run_wall ON core.outbox_events;
                DROP FUNCTION core.refuse_dry_run_commit();
                """);
        }
    }
}
