using Microsoft.EntityFrameworkCore.Migrations;
using Orvano.Infrastructure.Database;

#nullable disable

namespace Orvano.Modules.Logs.Persistence.Migrations
{
    /// <summary>
    /// The <c>logs</c> schema (spec 0065, AC-12), by hand: EF Core cannot describe a partitioned table. One table,
    /// <c>logs.entries</c>, range partitioned by day on <c>at</c>; the partitions themselves are made at startup and by
    /// <c>logs.partitions</c>, never here, and there is never a default partition. Identity columns on a partitioned table
    /// need PostgreSQL 17.
    /// </summary>
    internal partial class InitialLogs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    IF current_setting('server_version_num')::integer < 170000 THEN
                        RAISE EXCEPTION 'Orvano needs PostgreSQL 17 or newer (found %).', current_setting('server_version');
                    END IF;
                END
                $$;
                """);

            migrationBuilder.EnsureSchema(name: "logs");

            migrationBuilder.Sql(
                """
                CREATE TABLE logs.entries (
                    project_id uuid NOT NULL,
                    at timestamptz NOT NULL,
                    seq bigint GENERATED ALWAYS AS IDENTITY,
                    service text NOT NULL,
                    level text NOT NULL,
                    request_id uuid NULL,
                    message text NOT NULL,
                    fields jsonb NULL,
                    method text NULL,
                    route text NULL,
                    operation text NULL,
                    status smallint NULL,
                    duration_ms integer NULL,
                    error_code text NULL,
                    actor_type text NULL,
                    actor_id uuid NULL,
                    function_id uuid NULL,
                    run_id uuid NULL,
                    stream text NULL,
                    outcome text NULL,
                    CONSTRAINT pk_entries PRIMARY KEY (project_id, at, seq),
                    CONSTRAINT ck_entries_service CHECK (service IN ('api', 'functions', 'logs', 'sites')),
                    CONSTRAINT ck_entries_level CHECK (level IN ('debug', 'info', 'warn', 'error')),
                    CONSTRAINT ck_entries_message CHECK (octet_length(message) <= 8192),
                    CONSTRAINT ck_entries_fields CHECK (fields IS NULL OR (jsonb_typeof(fields) = 'object' AND octet_length(fields::text) <= 16384)),
                    CONSTRAINT ck_entries_stream CHECK (stream IS NULL OR stream IN ('stdout', 'stderr')),
                    CONSTRAINT ck_entries_actor_type CHECK (actor_type IS NULL OR actor_type IN ('account', 'user', 'api_key', 'agent', 'anonymous', 'function', 'system'))
                ) PARTITION BY RANGE (at);
                """);

            migrationBuilder.Sql("CREATE INDEX ix_entries_project_id_request_id ON logs.entries (project_id, request_id) WHERE request_id IS NOT NULL;");
            migrationBuilder.Sql("CREATE INDEX ix_entries_project_id_function_id_at ON logs.entries (project_id, function_id, at) WHERE function_id IS NOT NULL;");
            migrationBuilder.EnableProjectWall("logs", "entries");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE logs.entries;");
        }
    }
}
