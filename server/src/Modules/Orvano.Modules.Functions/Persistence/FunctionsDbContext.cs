using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Persistence;

/// <summary>
/// The <c>functions</c> schema (spec 0055, "Data model"): <c>functions</c>, their <c>builds</c> and each build's
/// <c>build_logs</c>; spec 0060 adds each function's run limits, its <c>deployments</c> and the project's sealed
/// <c>secrets</c>; all behind the project wall. Sources wait on disk under <c>Functions:SourcePath</c> and images
/// live in the executor, never here. The handlers read and write with raw SQL in this context's transactions; the
/// entities exist for the model and its migration.
/// </summary>
internal sealed class FunctionsDbContext(DbContextOptions<FunctionsDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "functions";

    public const string NameIndex = "ux_functions_project_id_name";

    public const string ActiveDeploymentIndex = "ux_deployments_function_id_active";

    public const string DeploymentBuildIndex = "ux_deployments_build_id";

    public DbSet<FunctionRecord> Functions => Set<FunctionRecord>();

    public DbSet<BuildRecord> Builds => Set<BuildRecord>();

    public DbSet<BuildLogRecord> BuildLogs => Set<BuildLogRecord>();

    public DbSet<DeploymentRecord> Deployments => Set<DeploymentRecord>();

    public DbSet<SecretRecord> Secrets => Set<SecretRecord>();

    public DbSet<RunRecord> Runs => Set<RunRecord>();

    public DbSet<TriggerRecord> Triggers => Set<TriggerRecord>();

    public DbSet<TriggerFiringRecord> TriggerFirings => Set<TriggerFiringRecord>();

    public DbSet<GitHubLinkRecord> GitHubLinks => Set<GitHubLinkRecord>();

    /// <summary>
    /// The one read of GitHub links across projects (spec 0066, AC-7): by repository ID and branch only, for the push
    /// target. A security definer function the app login may run.
    /// </summary>
    public const string FindGitHubLinks = "find_github_links";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
        var runtimes = string.Join(", ", FunctionRuntimes.All.Select(r => $"'{r.Id}'"));
        var reasons = string.Join(", ", FunctionBuildFailures.All.Select(r => $"'{r}'"));

        modelBuilder.Entity<FunctionRecord>(entity =>
        {
            entity.ToTable("functions", table =>
            {
                table.HasCheckConstraint("ck_functions_name", "name ~ '^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$'");
                table.HasCheckConstraint("ck_functions_runtime", $"runtime IN ({runtimes})");
                table.HasCheckConstraint("ck_functions_timeout_ms", "timeout_ms BETWEEN 1000 AND 300000");
                table.HasCheckConstraint("ck_functions_memory_mb", "memory_mb BETWEEN 128 AND 2048");
                table.HasCheckConstraint("ck_functions_concurrency", "concurrency BETWEEN 1 AND 100");
                table.HasCheckConstraint("ck_functions_invoke_rules", "cardinality(invoke_rules) <= 50");
            });
            entity.HasKey(f => f.Id);
            entity.Property(f => f.Id).ValueGeneratedNever();
            entity.Property(f => f.Name).IsRequired();
            entity.Property(f => f.Runtime).IsRequired();
            entity.Property(f => f.TimeoutMs).HasDefaultValue(15_000);
            entity.Property(f => f.MemoryMb).HasDefaultValue(256);
            entity.Property(f => f.Concurrency).HasDefaultValue(5);

            // Spec 0062, AC-1: who may call it, in Principal order; empty is closed to users and guests.
            entity.Property(f => f.InvokeRules).HasDefaultValueSql("'{}'::text[]");
            entity.HasIndex(f => new { f.ProjectId, f.Name }).IsUnique().HasDatabaseName(NameIndex);
        });

        modelBuilder.Entity<BuildRecord>(entity =>
        {
            entity.ToTable("builds", table =>
            {
                table.HasCheckConstraint("ck_builds_runtime", $"runtime IN ({runtimes})");
                table.HasCheckConstraint("ck_builds_status", "status IN ('queued', 'building', 'succeeded', 'failed', 'canceled')");
                table.HasCheckConstraint("ck_builds_failure_reason", $"(failure_reason IS NULL OR failure_reason IN ({reasons})) AND ((status = 'failed') = (failure_reason IS NOT NULL))");
                table.HasCheckConstraint("ck_builds_exit_code", "exit_code IS NULL OR failure_reason = 'exit_code'");
                table.HasCheckConstraint("ck_builds_image_id", "status <> 'succeeded' OR image_id IS NOT NULL");
                table.HasCheckConstraint("ck_builds_finished_at", "(status IN ('succeeded', 'failed', 'canceled')) = (finished_at IS NOT NULL)");
                table.HasCheckConstraint("ck_builds_source_format", "source_format IN ('zip', 'tar_gz', 'inline', 'github')");

                // Spec 0066: a build from GitHub carries all four git fields, any other none of them.
                table.HasCheckConstraint("ck_builds_git",
                    "(source_format = 'github') = (git_repository IS NOT NULL) AND (git_repository IS NULL) = (git_branch IS NULL) " +
                    "AND (git_repository IS NULL) = (git_commit IS NULL) AND (git_repository IS NULL) = (git_pushed_at IS NULL) " +
                    "AND (git_commit IS NULL OR git_commit ~ '^[0-9a-f]{40}$')");
                table.HasCheckConstraint("ck_builds_counts", "source_bytes >= 0 AND log_lines >= 0 AND log_bytes >= 0");
            });
            entity.HasKey(b => b.Id);
            entity.Property(b => b.Id).ValueGeneratedNever();
            entity.Property(b => b.Runtime).IsRequired();
            entity.Property(b => b.BaseImage).IsRequired();
            entity.Property(b => b.Status).IsRequired();
            entity.Property(b => b.SourceFormat).IsRequired();
            entity.Property(b => b.SourceSha256).IsRequired();
            entity.Property(b => b.LogLines).HasDefaultValue(0);
            entity.Property(b => b.LogBytes).HasDefaultValue(0L);
            entity.Property(b => b.LogTruncated).HasDefaultValue(false);
            entity.Property(b => b.Deploy).HasDefaultValue(false);
            entity.HasOne<FunctionRecord>().WithMany().HasForeignKey(b => b.FunctionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(b => b.ProjectId).HasDatabaseName("ix_builds_project_id_active").HasFilter("status IN ('queued', 'building')");
            entity.HasIndex(b => new { b.ProjectId, b.CreatedAt }).HasDatabaseName("ix_builds_project_id");
            entity.HasIndex(b => new { b.FunctionId, b.CreatedAt, b.Id }).IsDescending(false, true, true).HasDatabaseName("ix_builds_function_id_created_at");
            entity.HasIndex(b => new { b.Status, b.CreatedAt }).HasDatabaseName("ix_builds_status_created_at");

            // Spec 0066, AC-9: the order check and last_build read a function's GitHub builds newest push first.
            entity.HasIndex(b => new { b.FunctionId, b.GitPushedAt }).IsDescending(false, true).HasDatabaseName("ix_builds_function_id_git_pushed_at")
                .HasFilter("git_pushed_at IS NOT NULL");
        });

        modelBuilder.Entity<BuildLogRecord>(entity =>
        {
            entity.ToTable("build_logs", table =>
            {
                table.HasCheckConstraint("ck_build_logs_seq", "seq >= 1");
                table.HasCheckConstraint("ck_build_logs_stream", "stream IN (1, 2, 3)");
                table.HasCheckConstraint("ck_build_logs_text", "octet_length(text) <= 16384");
            });
            entity.HasKey(l => new { l.BuildId, l.Seq });
            entity.Property(l => l.Text).IsRequired();
            entity.HasOne<BuildRecord>().WithMany().HasForeignKey(l => l.BuildId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(l => l.ProjectId).HasDatabaseName("ix_build_logs_project_id");
        });

        modelBuilder.Entity<DeploymentRecord>(entity =>
        {
            entity.ToTable("deployments");
            entity.HasKey(d => d.Id);
            entity.Property(d => d.Id).ValueGeneratedNever();
            entity.Property(d => d.Active).HasDefaultValue(false);
            entity.HasOne<FunctionRecord>().WithMany().HasForeignKey(d => d.FunctionId).OnDelete(DeleteBehavior.Cascade);

            // NO ACTION is checked at the end of the statement, so a function delete's cascades remove both rows (spec 0060).
            entity.HasOne<BuildRecord>().WithMany().HasForeignKey(d => d.BuildId).OnDelete(DeleteBehavior.NoAction);
            entity.HasIndex(d => d.BuildId).IsUnique().HasDatabaseName(DeploymentBuildIndex);
            entity.HasIndex(d => d.FunctionId).IsUnique().HasFilter("active").HasDatabaseName(ActiveDeploymentIndex);
            entity.HasIndex(d => new { d.FunctionId, d.CreatedAt, d.Id }).IsDescending(false, true, true).HasDatabaseName("ix_deployments_function_id_created_at");
            entity.HasIndex(d => d.ProjectId).HasDatabaseName("ix_deployments_project_id");
        });

        modelBuilder.Entity<SecretRecord>(entity =>
        {
            entity.ToTable("secrets", table => table.HasCheckConstraint("ck_secrets_name", "name ~ '^[A-Za-z_][A-Za-z0-9_]{0,127}$'"));
            entity.HasKey(x => new { x.ProjectId, x.Name });
            entity.Property(x => x.Value).IsRequired();
        });

        // Spec 0062, AC-11: one row per call that reached the executor, written once, never updated.
        modelBuilder.Entity<RunRecord>(entity =>
        {
            entity.ToTable("runs", table =>
            {
                table.HasCheckConstraint("ck_runs_trigger", "trigger IN ('http', 'call', 'event', 'cron')");
                table.HasCheckConstraint("ck_runs_trigger_id", "(trigger IN ('event', 'cron')) = (trigger_id IS NOT NULL)");
                table.HasCheckConstraint("ck_runs_caller_type", "caller_type IN ('guest', 'user', 'api_key', 'agent', 'function', 'account', 'system')");
                table.HasCheckConstraint("ck_runs_caller_id", "(caller_type IN ('guest', 'system')) = (caller_id IS NULL)");
                table.HasCheckConstraint("ck_runs_depth", "depth BETWEEN 1 AND 11");
                table.HasCheckConstraint("ck_runs_outcome",
                    "outcome IN ('ok', 'timeout', 'out_of_memory', 'crashed', 'start_failed', 'response_too_large', 'bad_answer', 'busy', 'unavailable', 'failed', 'canceled', 'not_deployed', 'secrets_unavailable', 'depth_exceeded')");
                // Spec 0064, AC-14: only a triggered try records a refusal, and only not_deployed and depth_exceeded lack a deployment.
                table.HasCheckConstraint("ck_runs_refusal", "outcome NOT IN ('not_deployed', 'secrets_unavailable', 'depth_exceeded') OR trigger IN ('event', 'cron')");
                table.HasCheckConstraint("ck_runs_deployment_id", "deployment_id IS NOT NULL OR outcome IN ('not_deployed', 'depth_exceeded')");
                table.HasCheckConstraint("ck_runs_status", "(outcome = 'ok') = (status IS NOT NULL) AND (status IS NULL OR status BETWEEN 200 AND 599)");
                table.HasCheckConstraint("ck_runs_counts", "duration_ms >= 0 AND logs_dropped >= 0");
            });
            entity.HasKey(r => r.Id);
            entity.Property(r => r.Id).ValueGeneratedNever();
            entity.Property(r => r.Trigger).IsRequired();
            entity.Property(r => r.CallerType).IsRequired();
            entity.Property(r => r.Method).IsRequired();
            entity.Property(r => r.Outcome).IsRequired();
            entity.Property(r => r.Logs).HasColumnType("jsonb").IsRequired();
            entity.Property(r => r.LogsDropped).HasDefaultValue(0);
            entity.HasOne<FunctionRecord>().WithMany().HasForeignKey(r => r.FunctionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(r => new { r.FunctionId, r.StartedAt, r.Id }).IsDescending(false, true, true).HasDatabaseName("ix_runs_function_id_started_at");
            entity.HasIndex(r => r.StartedAt).HasDatabaseName("ix_runs_started_at");
            entity.HasIndex(r => new { r.ProjectId, r.StartedAt, r.Id }).IsDescending(false, true, true).HasDatabaseName("ix_runs_project_id_started_at");
            entity.HasIndex(r => new { r.TriggerId, r.StartedAt, r.Id }).IsDescending(false, true, true).HasFilter("trigger_id IS NOT NULL")
                .HasDatabaseName("ix_runs_trigger_id_started_at");
        });

        // Spec 0064: a function's event and cron triggers, and the firings an event trigger queues.
        modelBuilder.Entity<TriggerRecord>(entity =>
        {
            entity.ToTable("triggers", table =>
            {
                table.HasCheckConstraint("ck_triggers_kind", "kind IN ('event', 'cron')");
                table.HasCheckConstraint("ck_triggers_event",
                    "(kind = 'event') = (events IS NOT NULL) AND (events IS NULL OR cardinality(events) BETWEEN 1 AND 20)");
                table.HasCheckConstraint("ck_triggers_cron", "(kind = 'cron') = (cron IS NOT NULL) AND (kind = 'cron') = (time_zone IS NOT NULL)");
                table.HasCheckConstraint("ck_triggers_description", "description IS NULL OR char_length(description) <= 200");
                table.HasCheckConstraint("ck_triggers_dropped", "dropped_firings >= 0");
            });
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Id).ValueGeneratedNever();
            entity.Property(t => t.Kind).IsRequired();
            entity.Property(t => t.DroppedFirings).HasDefaultValue(0L);
            entity.HasOne<FunctionRecord>().WithMany().HasForeignKey(t => t.FunctionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(t => new { t.FunctionId, t.CreatedAt, t.Id }).HasDatabaseName("ix_triggers_function_id_created_at");
            entity.HasIndex(t => new { t.ProjectId, t.Kind }).HasDatabaseName("ix_triggers_project_id_kind");
        });

        modelBuilder.Entity<TriggerFiringRecord>(entity =>
        {
            entity.ToTable("trigger_firings", table => table.HasCheckConstraint("ck_trigger_firings_depth", "depth BETWEEN 1 AND 10"));
            entity.HasKey(f => f.Id);
            entity.Property(f => f.Id).ValueGeneratedNever();
            entity.Property(f => f.EventType).IsRequired();
            entity.Property(f => f.Body).IsRequired();
            entity.HasOne<TriggerRecord>().WithMany().HasForeignKey(f => f.TriggerId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(f => new { f.TriggerId, f.EventId }).IsUnique().HasDatabaseName("ux_trigger_firings_trigger_id_event_id");
            entity.HasIndex(f => f.ProjectId).HasDatabaseName("ix_trigger_firings_project_id");
            entity.HasIndex(f => f.CreatedAt).HasDatabaseName("ix_trigger_firings_created_at");
        });

        modelBuilder.Entity<GitHubLinkRecord>(entity =>
        {
            entity.ToTable("github_links", table =>
            {
                table.HasCheckConstraint("ck_github_links_repository_id", "repository_id > 0");
                table.HasCheckConstraint("ck_github_links_repository", "char_length(repository) BETWEEN 3 AND 140");
                table.HasCheckConstraint("ck_github_links_branch", "octet_length(branch) BETWEEN 1 AND 255");
                table.HasCheckConstraint("ck_github_links_folder", "octet_length(folder) <= 1024");
            });
            entity.HasKey(l => l.FunctionId);
            entity.Property(l => l.Repository).IsRequired();
            entity.Property(l => l.Branch).IsRequired();
            entity.Property(l => l.Folder).IsRequired();
            entity.HasOne<FunctionRecord>().WithOne().HasForeignKey<GitHubLinkRecord>(l => l.FunctionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(l => l.ProjectId).HasDatabaseName("ix_github_links_project_id");
            entity.HasIndex(l => new { l.RepositoryId, l.Branch }).HasDatabaseName("ix_github_links_repository_id_branch");
        });
    }
}

/// <summary>A <c>functions.github_links</c> row (spec 0066, AC-8): where one function deploys from.</summary>
internal sealed class GitHubLinkRecord
{
    public FunctionId FunctionId { get; set; }

    public ProjectId ProjectId { get; set; }

    public long RepositoryId { get; set; }

    public string Repository { get; set; } = "";

    public string Branch { get; set; } = "";

    public string Folder { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A <c>functions.functions</c> row.</summary>
internal sealed class FunctionRecord
{
    public FunctionId Id { get; set; }

    public ProjectId ProjectId { get; set; }

    public string Name { get; set; } = "";

    public string Runtime { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public int TimeoutMs { get; set; }

    public int MemoryMb { get; set; }

    public int Concurrency { get; set; }

    public string[] InvokeRules { get; set; } = [];
}

/// <summary>A <c>functions.builds</c> row.</summary>
internal sealed class BuildRecord
{
    public BuildId Id { get; set; }

    public ProjectId ProjectId { get; set; }

    public FunctionId FunctionId { get; set; }

    public string Runtime { get; set; } = "";

    public string BaseImage { get; set; } = "";

    public string? BaseImageId { get; set; }

    public string? ImageId { get; set; }

    public string Status { get; set; } = "";

    public string? FailureReason { get; set; }

    public long? ExitCode { get; set; }

    public string SourceFormat { get; set; } = "";

    public long SourceBytes { get; set; }

    public string SourceSha256 { get; set; } = "";

    public int LogLines { get; set; }

    public long LogBytes { get; set; }

    public bool LogTruncated { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public bool Deploy { get; set; }

    public string? GitRepository { get; set; }

    public string? GitBranch { get; set; }

    public string? GitCommit { get; set; }

    public DateTimeOffset? GitPushedAt { get; set; }

    /// <summary>When an image rebuild after an instance restore was queued (spec 0092, AC-18); null when none is queued or running.</summary>
    public DateTimeOffset? RebuildQueuedAt { get; set; }
}

/// <summary>A <c>functions.build_logs</c> row.</summary>
internal sealed class BuildLogRecord
{
    public BuildId BuildId { get; set; }

    public int Seq { get; set; }

    public ProjectId ProjectId { get; set; }

    public short Stream { get; set; }

    public string Text { get; set; } = "";

    public DateTimeOffset At { get; set; }
}

/// <summary>A <c>functions.deployments</c> row (spec 0060): a succeeded build its function may run.</summary>
internal sealed class DeploymentRecord
{
    public DeploymentId Id { get; set; }

    public ProjectId ProjectId { get; set; }

    public FunctionId FunctionId { get; set; }

    public BuildId BuildId { get; set; }

    public bool Active { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }
}

/// <summary>A <c>functions.secrets</c> row (spec 0060): a value sealed by <c>ISecretProtector</c>, never plaintext.</summary>
internal sealed class SecretRecord
{
    public ProjectId ProjectId { get; set; }

    public string Name { get; set; } = "";

    public byte[] Value { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class RunRecord
{
    public RunId Id { get; set; }

    public ProjectId ProjectId { get; set; }

    public FunctionId FunctionId { get; set; }

    public DeploymentId? DeploymentId { get; set; }

    public RunId? ParentRunId { get; set; }

    public string Trigger { get; set; } = "";

    public TriggerId? TriggerId { get; set; }

    public string CallerType { get; set; } = "";

    public Guid? CallerId { get; set; }

    public string Method { get; set; } = "";

    public short Depth { get; set; }

    public RequestId RequestId { get; set; }

    public string Outcome { get; set; } = "";

    public int? Status { get; set; }

    public long DurationMs { get; set; }

    public bool ColdStart { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public string Logs { get; set; } = "[]";

    public int LogsDropped { get; set; }

    public bool LogsComplete { get; set; }
}

/// <summary>A <c>functions.triggers</c> row (spec 0064).</summary>
internal sealed class TriggerRecord
{
    public TriggerId Id { get; set; }

    public ProjectId ProjectId { get; set; }

    public FunctionId FunctionId { get; set; }

    public string Kind { get; set; } = "";

    public string[]? Events { get; set; }

    public string? Cron { get; set; }

    public string? TimeZone { get; set; }

    public string? Description { get; set; }

    public bool Enabled { get; set; }

    public DateTimeOffset ArmedAt { get; set; }

    public long DroppedFirings { get; set; }

    public DateTimeOffset? LastDroppedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A <c>functions.trigger_firings</c> row (spec 0064, AC-7): one queued event firing and the body it sends.</summary>
internal sealed class TriggerFiringRecord
{
    public Guid Id { get; set; }

    public ProjectId ProjectId { get; set; }

    public TriggerId TriggerId { get; set; }

    public Guid EventId { get; set; }

    public string EventType { get; set; } = "";

    public short Depth { get; set; }

    public RunId? ParentRunId { get; set; }

    public string Body { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }
}

internal sealed class FunctionsDbContextDesignTimeFactory : IDesignTimeDbContextFactory<FunctionsDbContext>
{
    public FunctionsDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<FunctionsDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, FunctionsDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
