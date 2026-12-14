using Microsoft.EntityFrameworkCore.Migrations;
using Orvano.Infrastructure.Database;

#nullable disable

namespace Orvano.Modules.Usage.Persistence.Migrations
{
    /// <summary>
    /// The <c>usage</c> schema (spec 0084, "Data model"), by hand: the context has no entities. <c>usage.hours</c> holds
    /// one row per project per UTC hour of added counts; <c>usage.gauges</c> one row per project of measured values. Both
    /// sit behind the project wall, and their primary keys lead on <c>project_id</c>.
    /// </summary>
    internal partial class InitialUsage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(name: "usage");

            migrationBuilder.Sql(
                """
                CREATE TABLE usage.hours (
                    project_id uuid NOT NULL,
                    hour timestamptz NOT NULL,
                    requests bigint NOT NULL DEFAULT 0,
                    errors bigint NOT NULL DEFAULT 0,
                    function_runs bigint NOT NULL DEFAULT 0,
                    function_failures bigint NOT NULL DEFAULT 0,
                    CONSTRAINT pk_hours PRIMARY KEY (project_id, hour),
                    CONSTRAINT ck_hours_hour CHECK (date_trunc('hour', hour AT TIME ZONE 'UTC') = hour AT TIME ZONE 'UTC'),
                    CONSTRAINT ck_hours_counts CHECK (requests >= 0 AND errors >= 0 AND function_runs >= 0 AND function_failures >= 0)
                );
                """);

            migrationBuilder.Sql(
                """
                CREATE TABLE usage.gauges (
                    project_id uuid NOT NULL,
                    users_total bigint NOT NULL,
                    users_active_24h bigint NOT NULL,
                    users_active_7d bigint NOT NULL,
                    storage_bytes bigint NOT NULL,
                    storage_files bigint NOT NULL,
                    failing_webhooks integer NOT NULL,
                    failing_domains integer NOT NULL,
                    measured_at timestamptz NOT NULL,
                    CONSTRAINT pk_gauges PRIMARY KEY (project_id)
                );
                """);

            migrationBuilder.EnableProjectWall("usage", "hours");
            migrationBuilder.EnableProjectWall("usage", "gauges");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE usage.gauges;");
            migrationBuilder.Sql("DROP TABLE usage.hours;");
        }
    }
}
