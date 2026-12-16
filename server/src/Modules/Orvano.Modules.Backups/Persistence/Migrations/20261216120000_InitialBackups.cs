using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Orvano.Modules.Backups.Persistence.Migrations
{
    /// <summary>
    /// The <c>backups</c> schema (spec 0092, "Data model"), by hand: the context has no entities. The three tables are
    /// the instance's backup record, exempt from the project wall: instance runs belong to no project, and one run lock
    /// orders every backup and restore, so a request checks open runs and restores across projects. Project reads filter
    /// by <c>project_id</c> in code, and only the module's <c>Persistence</c> folder names them (<c>BackupTablesAllowListTests</c>).
    /// </summary>
    internal partial class InitialBackups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(name: "backups");

            migrationBuilder.Sql(
                """
                CREATE TABLE backups.runs (
                    id uuid NOT NULL,
                    kind text NOT NULL,
                    project_id uuid NULL,
                    status text NOT NULL,
                    target text NOT NULL,
                    requested_by_type text NULL,
                    requested_by_id text NULL,
                    created_at timestamptz NOT NULL,
                    started_at timestamptz NULL,
                    finished_at timestamptz NULL,
                    expires_at timestamptz NULL,
                    database_bytes bigint NULL,
                    files_bytes bigint NULL,
                    total_bytes bigint NULL,
                    orvano_version text NOT NULL,
                    master_key_id text NULL,
                    failure_reason text NULL,
                    CONSTRAINT pk_runs PRIMARY KEY (id),
                    CONSTRAINT ck_runs_kind CHECK (kind IN ('nightly', 'manual', 'pre_restore', 'pre_upgrade', 'project')),
                    CONSTRAINT ck_runs_status CHECK (status IN ('queued', 'running', 'succeeded', 'failed')),
                    CONSTRAINT ck_runs_target CHECK (target IN ('local', 's3')),
                    CONSTRAINT ck_runs_project CHECK (kind <> 'project' OR project_id IS NOT NULL),
                    CONSTRAINT ck_runs_requested_by CHECK (requested_by_type IS NULL OR requested_by_type IN ('account', 'agent_token', 'cli'))
                );
                CREATE INDEX ix_runs_project ON backups.runs (project_id, created_at DESC, id DESC);
                CREATE INDEX ix_runs_kind ON backups.runs (kind, created_at DESC, id DESC);
                CREATE INDEX ix_runs_open ON backups.runs (status) WHERE status IN ('queued', 'running');
                """);

            migrationBuilder.Sql(
                """
                CREATE TABLE backups.run_projects (
                    run_id uuid NOT NULL,
                    project_id uuid NOT NULL,
                    fingerprint text NOT NULL,
                    CONSTRAINT pk_run_projects PRIMARY KEY (run_id, project_id),
                    CONSTRAINT fk_run_projects_run FOREIGN KEY (run_id) REFERENCES backups.runs (id) ON DELETE CASCADE
                );
                CREATE INDEX ix_run_projects_project ON backups.run_projects (project_id);
                """);

            migrationBuilder.Sql(
                """
                CREATE TABLE backups.restores (
                    id uuid NOT NULL,
                    project_id uuid NOT NULL,
                    backup_id uuid NULL,
                    safety_backup_id uuid NULL,
                    status text NOT NULL,
                    requested_by uuid NOT NULL,
                    created_at timestamptz NOT NULL,
                    started_at timestamptz NULL,
                    finished_at timestamptz NULL,
                    tables integer NULL,
                    rows bigint NULL,
                    failure_reason text NULL,
                    CONSTRAINT pk_restores PRIMARY KEY (id),
                    CONSTRAINT ck_restores_status CHECK (status IN ('queued', 'running', 'succeeded', 'failed')),
                    CONSTRAINT fk_restores_backup FOREIGN KEY (backup_id) REFERENCES backups.runs (id) ON DELETE SET NULL,
                    CONSTRAINT fk_restores_safety FOREIGN KEY (safety_backup_id) REFERENCES backups.runs (id) ON DELETE SET NULL
                );
                CREATE INDEX ix_restores_project ON backups.restores (project_id, created_at DESC, id DESC);
                CREATE INDEX ix_restores_open ON backups.restores (status) WHERE status IN ('queued', 'running');
                CREATE INDEX ix_restores_backup ON backups.restores (backup_id);
                CREATE INDEX ix_restores_safety ON backups.restores (safety_backup_id);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE backups.restores;");
            migrationBuilder.Sql("DROP TABLE backups.run_projects;");
            migrationBuilder.Sql("DROP TABLE backups.runs;");
        }
    }
}
