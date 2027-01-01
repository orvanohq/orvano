using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;

namespace Orvano.Modules.Sites.Persistence;

/// <summary>
/// The <c>sites</c> schema (spec 0076, "Data model"; spec 0082 adds <c>framework</c>, the build fields and
/// <c>build_logs</c>, spec 0083 <c>domains</c>, spec 0087 <c>github_links</c>, <c>aliases</c> and the deployments' git fields): <c>sites</c>, <c>deployments</c>, <c>deployment_files</c>, <c>blobs</c>,
/// <c>build_logs</c> and <c>domains</c>, every table behind the project wall. The module reads and writes them with plain Npgsql
/// (<see cref="SitesSql"/>); this context describes the tables for the migrations; the baseline's hand
/// written part adds the wall, the pointers' composite foreign keys and <c>sites.find_route</c>.
/// </summary>
internal sealed class SitesDbContext(DbContextOptions<SitesDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "sites";

    /// <summary>The one instance wide unique index on site names (AC-2).</summary>
    public const string NameIndex = "ux_sites_name";

    /// <summary>The route lookup function the host branch runs (AC-10), granted to the app login.</summary>
    public const string FindRoute = "find_route";

    /// <summary>The custom domain host set's read (spec 0083, AC-8), granted to the app login.</summary>
    public const string DomainRoutes = "domain_routes";

    /// <summary>The check job's due rows across projects (spec 0083, AC-6), granted to the app login.</summary>
    public const string DueDomains = "due_domains";

    /// <summary>The verified holder of a name across projects (spec 0083, AC-5), granted to the app login.</summary>
    public const string HolderOf = "holder_of";

    /// <summary>Makes a pending domain due now across projects (spec 0083, AC-6), granted to the app login.</summary>
    public const string MakeDue = "make_due";

    /// <summary>The sites linked to a repository across projects, for a push (spec 0087, AC-5), granted to the app login.</summary>
    public const string FindGitHubLinks = "find_github_links";

    /// <summary>The sites holding preview prune candidates across projects (spec 0087, AC-13), granted to the app login.</summary>
    public const string PrunableSites = "prunable_sites";

    /// <summary>One branch alias per site and branch (spec 0087, AC-8).</summary>
    public const string BranchAliasIndex = "ux_aliases_site_id_branch";

    /// <summary>One pull request alias per site and number (spec 0087, AC-9).</summary>
    public const string PullRequestAliasIndex = "ux_aliases_site_id_pull_request";

    /// <summary>A name once per project (spec 0083, AC-2).</summary>
    public const string DomainIndex = "ux_domains_project_domain";

    /// <summary>At most one verified holder of a name on the instance (spec 0083, AC-2).</summary>
    public const string VerifiedIndex = "ux_domains_verified";

    public DbSet<SiteRecord> Sites => Set<SiteRecord>();

    public DbSet<DeploymentRecord> Deployments => Set<DeploymentRecord>();

    public DbSet<DeploymentFileRecord> DeploymentFiles => Set<DeploymentFileRecord>();

    public DbSet<BlobRecord> Blobs => Set<BlobRecord>();

    public DbSet<DomainRecord> Domains => Set<DomainRecord>();

    public DbSet<BuildLogRecord> BuildLogs => Set<BuildLogRecord>();

    public DbSet<GitHubLinkRecord> GitHubLinks => Set<GitHubLinkRecord>();

    public DbSet<AliasRecord> Aliases => Set<AliasRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<SiteRecord>(entity =>
        {
            entity.ToTable("sites", table =>
            {
                table.HasCheckConstraint("ck_sites_name", "name ~ '^[a-z0-9]([a-z0-9-]{0,28}[a-z0-9])?$' AND position('--' in name) = 0");
                table.HasCheckConstraint("ck_sites_env", "jsonb_typeof(env_production) = 'object' AND jsonb_typeof(env_preview) = 'object'");
                table.HasCheckConstraint("ck_sites_framework", "framework IN ('static', 'nextjs')");
            });
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Id).ValueGeneratedNever();
            entity.Property(s => s.Name).IsRequired();
            entity.Property(s => s.Framework).IsRequired().HasDefaultValue("static");
            entity.Property(s => s.EnvProduction).HasColumnType("jsonb").IsRequired().HasDefaultValueSql("'{}'::jsonb");
            entity.Property(s => s.EnvPreview).HasColumnType("jsonb").IsRequired().HasDefaultValueSql("'{}'::jsonb");
            entity.HasIndex(s => s.Name).IsUnique().HasDatabaseName(NameIndex);
            entity.HasIndex(s => s.ProjectId).HasDatabaseName("ix_sites_project_id");
        });

        modelBuilder.Entity<DeploymentRecord>(entity =>
        {
            entity.ToTable("deployments", table =>
            {
                table.HasCheckConstraint("ck_deployments_archive_format", "archive_format IN ('zip', 'tar_gz')");
                table.HasCheckConstraint("ck_deployments_file_count",
                    "total_bytes >= 0 AND ((kind = 'static' AND status = 'ready' AND file_count >= 1) OR (kind = 'static' AND status = 'failed' AND file_count = 0) "
                    + "OR (kind = 'nextjs' AND file_count = 0))");
                table.HasCheckConstraint("ck_deployments_kind", "kind IN ('static', 'nextjs')");
                table.HasCheckConstraint("ck_deployments_status",
                    "status IN ('queued', 'building', 'ready', 'failed', 'expired') AND (kind = 'nextjs' OR status = 'ready' OR (status = 'failed' AND source = 'github'))");
                table.HasCheckConstraint("ck_deployments_source", "source IN ('upload', 'github')");
                table.HasCheckConstraint("ck_deployments_git",
                    "(source = 'upload' AND git_repository IS NULL AND git_repository_id IS NULL AND git_branch IS NULL AND git_commit IS NULL AND git_pushed_at IS NULL "
                    + "AND git_target IS NULL) OR (source = 'github' AND git_repository IS NOT NULL AND git_repository_id > 0 AND git_branch IS NOT NULL "
                    + "AND git_commit ~ '^[0-9a-f]{40}$' AND git_pushed_at IS NOT NULL AND git_target IN ('production', 'preview'))");
                table.HasCheckConstraint("ck_deployments_failure",
                    "(status = 'failed') = (failure_reason IS NOT NULL) AND (exit_code IS NULL OR failure_reason = 'exit_code') AND (failure_reason IS NULL OR failure_reason IN "
                    + "('exit_code', 'timeout', 'out_of_memory', 'disk_limit', 'start_failed', 'source_invalid', 'source_too_large', 'source_missing', "
                    + "'runtime_unavailable', 'queue_timeout', 'executor_unavailable', 'interrupted', 'internal', 'source_unavailable', 'limit_reached'))");
                table.HasCheckConstraint("ck_deployments_log", "log_lines >= 0 AND log_bytes >= 0");
            });
            entity.HasKey(d => d.Id);
            entity.Property(d => d.Id).ValueGeneratedNever();
            entity.Property(d => d.ArchiveFormat).IsRequired();
            entity.Property(d => d.Kind).IsRequired().HasDefaultValue("static");
            entity.Property(d => d.Status).IsRequired().HasDefaultValue("ready");
            entity.Property(d => d.LogLines).HasDefaultValue(0);
            entity.Property(d => d.LogBytes).HasDefaultValue(0L);
            entity.Property(d => d.LogTruncated).HasDefaultValue(false);
            entity.Property(d => d.PromoteOnReady).HasDefaultValue(false);
            entity.Property(d => d.Source).IsRequired().HasDefaultValue("upload");
            entity.Property(d => d.ActorType).IsRequired();
            entity.HasOne<SiteRecord>().WithMany().HasForeignKey(d => d.SiteId).OnDelete(DeleteBehavior.Cascade);
            // Named in the model: two unnamed indexes on the same column are one index to EF Core, and the filtered one below would win.
            entity.HasIndex(d => d.ProjectId, "ix_deployments_project_id");
            entity.HasIndex(d => new { d.SiteId, d.CreatedAt, d.Id }).IsDescending(false, true, true).HasDatabaseName("ix_deployments_site_id_created_at");
            entity.HasIndex(d => new { d.SiteId, d.Id }).IsUnique().HasDatabaseName("ux_deployments_site_id_id");
            entity.HasIndex(d => d.ProjectId).HasDatabaseName("ix_deployments_active_project_id").HasFilter("status IN ('queued', 'building')");
            entity.HasIndex(d => new { d.Status, d.CreatedAt }).HasDatabaseName("ix_deployments_active_status_created_at")
                .HasFilter("status IN ('queued', 'building')");
            entity.HasIndex(d => new { d.SiteId, d.GitBranch, d.GitPushedAt }).IsDescending(false, false, true).HasDatabaseName("ix_deployments_site_id_git_branch")
                .HasFilter("git_branch IS NOT NULL");
            entity.HasIndex(d => new { d.SiteId, d.CreatedAt }).HasDatabaseName("ix_deployments_preview_site_id_created_at").HasFilter("git_target = 'preview'");
        });

        modelBuilder.Entity<GitHubLinkRecord>(entity =>
        {
            entity.ToTable("github_links", table =>
            {
                table.HasCheckConstraint("ck_github_links_previews", "previews IN ('all', 'pull_requests', 'none')");
                table.HasCheckConstraint("ck_github_links_repository_id", "repository_id > 0");
                table.HasCheckConstraint("ck_github_links_branch", "octet_length(production_branch) BETWEEN 1 AND 255");
                table.HasCheckConstraint("ck_github_links_folder", "octet_length(folder) <= 1024");
            });
            entity.HasKey(l => l.SiteId);
            entity.Property(l => l.Repository).IsRequired();
            entity.Property(l => l.ProductionBranch).IsRequired();
            entity.Property(l => l.Folder).IsRequired();
            entity.Property(l => l.Previews).IsRequired().HasDefaultValue("all");
            entity.HasOne<SiteRecord>().WithOne().HasForeignKey<GitHubLinkRecord>(l => l.SiteId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(l => l.ProjectId).HasDatabaseName("ix_github_links_project_id");
            entity.HasIndex(l => l.RepositoryId).HasDatabaseName("ix_github_links_repository_id");
        });

        modelBuilder.Entity<AliasRecord>(entity =>
        {
            entity.ToTable("aliases", table =>
            {
                table.HasCheckConstraint("ck_aliases_label", "label ~ '^[a-z0-9]([a-z0-9-]{0,59}[a-z0-9])?$' AND position('--' in label) = 0");
                table.HasCheckConstraint("ck_aliases_kind",
                    "(kind = 'branch' AND pull_request IS NULL AND closed_at IS NULL) OR (kind = 'pull_request' AND pull_request >= 1)");
                table.HasCheckConstraint("ck_aliases_closed", "closed_at IS NULL OR deployment_id IS NULL");
            });
            entity.HasKey(a => new { a.SiteId, a.Label });
            entity.Property(a => a.Label).IsRequired();
            entity.Property(a => a.Kind).IsRequired();
            entity.Property(a => a.Branch).IsRequired();
            entity.HasOne<SiteRecord>().WithMany().HasForeignKey(a => a.SiteId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(a => a.ProjectId).HasDatabaseName("ix_aliases_project_id");
            entity.HasIndex(a => new { a.SiteId, a.Branch }).IsUnique().HasFilter("kind = 'branch'").HasDatabaseName(BranchAliasIndex);
            entity.HasIndex(a => new { a.SiteId, a.PullRequest }).IsUnique().HasFilter("kind = 'pull_request'").HasDatabaseName(PullRequestAliasIndex);
            entity.HasIndex(a => new { a.SiteId, a.DeploymentId }).HasDatabaseName("ix_aliases_site_id_deployment_id");
        });

        modelBuilder.Entity<BuildLogRecord>(entity =>
        {
            entity.ToTable("build_logs", table =>
            {
                table.HasCheckConstraint("ck_build_logs_seq", "seq >= 1");
                table.HasCheckConstraint("ck_build_logs_stream", "stream IN (1, 2, 3)");
                table.HasCheckConstraint("ck_build_logs_text", "octet_length(text) <= 16384");
            });
            entity.HasKey(l => new { l.DeploymentId, l.Seq });
            entity.Property(l => l.Text).IsRequired();
            entity.HasOne<DeploymentRecord>().WithMany().HasForeignKey(l => l.DeploymentId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(l => l.ProjectId).HasDatabaseName("ix_build_logs_project_id");
        });

        modelBuilder.Entity<DeploymentFileRecord>(entity =>
        {
            entity.ToTable("deployment_files", table =>
            {
                table.HasCheckConstraint("ck_deployment_files_sha256", "octet_length(sha256) = 32");
                table.HasCheckConstraint("ck_deployment_files_size", "size >= 0");
            });
            entity.HasKey(f => new { f.DeploymentId, f.Path });
            entity.Property(f => f.Path).IsRequired();
            entity.Property(f => f.Sha256).IsRequired();
            entity.HasOne<DeploymentRecord>().WithMany().HasForeignKey(f => f.DeploymentId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(f => f.ProjectId).HasDatabaseName("ix_deployment_files_project_id");
        });

        modelBuilder.Entity<BlobRecord>(entity =>
        {
            entity.ToTable("blobs", table =>
            {
                table.HasCheckConstraint("ck_blobs_sha256", "octet_length(sha256) = 32");
                table.HasCheckConstraint("ck_blobs_size", "size >= 0");
            });
            entity.HasKey(b => new { b.SiteId, b.Sha256 });
            entity.HasOne<SiteRecord>().WithMany().HasForeignKey(b => b.SiteId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(b => b.ProjectId).HasDatabaseName("ix_blobs_project_id");
        });

        modelBuilder.Entity<DomainRecord>(entity =>
        {
            entity.ToTable("domains", table =>
            {
                table.HasCheckConstraint("ck_domains_domain", "length(domain) BETWEEN 3 AND 253 AND domain ~ '^[a-z0-9.-]+$'");
                table.HasCheckConstraint("ck_domains_status", "status IN ('pending', 'verified')");
                table.HasCheckConstraint("ck_domains_token", "length(verification_token) = 32");
                table.HasCheckConstraint("ck_domains_target", "(deployment_id IS NULL OR site_id IS NOT NULL) AND (site_id IS NULL OR function_id IS NULL)");
                table.HasCheckConstraint("ck_domains_check_result",
                    "check_result IS NULL OR check_result IN ('verified', 'record_missing', 'dns_error', 'held_elsewhere')");
            });
            entity.HasKey(d => d.Id);
            entity.Property(d => d.Id).ValueGeneratedNever();
            entity.Property(d => d.Domain).IsRequired();
            entity.Property(d => d.Status).IsRequired();
            entity.Property(d => d.VerificationToken).IsRequired();
            entity.HasOne<SiteRecord>().WithMany().HasForeignKey(d => d.SiteId).OnDelete(DeleteBehavior.NoAction);
            entity.HasIndex(d => new { d.ProjectId, d.Domain }).IsUnique().HasDatabaseName(DomainIndex);
            entity.HasIndex(d => d.Domain).IsUnique().HasFilter("status = 'verified'").HasDatabaseName(VerifiedIndex);
            entity.HasIndex(d => new { d.Status, d.NextCheckAt }).HasDatabaseName("ix_domains_status_next_check_at");
            entity.HasIndex(d => d.SiteId).HasDatabaseName("ix_domains_site_id");
        });
    }
}

/// <summary>A <c>sites.domains</c> row (spec 0083): a custom domain of a project, its proof and its target.</summary>
internal sealed class DomainRecord
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public string Domain { get; set; } = "";

    public string Status { get; set; } = "";

    public string VerificationToken { get; set; } = "";

    public Guid? SiteId { get; set; }

    public Guid? DeploymentId { get; set; }

    public Guid? FunctionId { get; set; }

    public DateTimeOffset PendingSince { get; set; }

    public DateTimeOffset? VerifiedAt { get; set; }

    public DateTimeOffset? CheckedAt { get; set; }

    public DateTimeOffset? FailingSince { get; set; }

    public DateTimeOffset? NextCheckAt { get; set; }

    public string? CheckResult { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A <c>sites.github_links</c> row (spec 0087, AC-2): the one repository a site deploys from.</summary>
internal sealed class GitHubLinkRecord
{
    public Guid SiteId { get; set; }

    public Guid ProjectId { get; set; }

    public long RepositoryId { get; set; }

    public string Repository { get; set; } = "";

    public string ProductionBranch { get; set; } = "";

    public string Folder { get; set; } = "";

    public string Previews { get; set; } = "all";

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A <c>sites.aliases</c> row (spec 0087, AC-8): a branch's or pull request's stable address of a site.</summary>
internal sealed class AliasRecord
{
    public Guid SiteId { get; set; }

    public string Label { get; set; } = "";

    public Guid ProjectId { get; set; }

    public string Kind { get; set; } = "";

    public string Branch { get; set; } = "";

    public int? PullRequest { get; set; }

    public Guid? DeploymentId { get; set; }

    public DateTimeOffset? ClosedAt { get; set; }

    public DateTimeOffset? EventAt { get; set; }

    public long? InstallationId { get; set; }

    public string? Repository { get; set; }

    public long? CommentId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A <c>sites.sites</c> row.</summary>
internal sealed class SiteRecord
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public string Name { get; set; } = "";

    public string Framework { get; set; } = "static";

    public Guid? ProductionDeploymentId { get; set; }

    public Guid? PreviousProductionDeploymentId { get; set; }

    public string EnvProduction { get; set; } = "{}";

    public string EnvPreview { get; set; } = "{}";

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A <c>sites.deployments</c> row: one upload, never changed.</summary>
internal sealed class DeploymentRecord
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public Guid SiteId { get; set; }

    public string ArchiveFormat { get; set; } = "";

    public int FileCount { get; set; }

    public long TotalBytes { get; set; }

    public string? Fallback { get; set; }

    public string ActorType { get; set; } = "";

    public Guid? ActorId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public string Kind { get; set; } = "static";

    public string Status { get; set; } = "ready";

    public string? FailureReason { get; set; }

    public long? ExitCode { get; set; }

    public string? ImageId { get; set; }

    public string? BaseImage { get; set; }

    public string? BaseImageId { get; set; }

    public string? SourceSha256 { get; set; }

    public int LogLines { get; set; }

    public long LogBytes { get; set; }

    public bool LogTruncated { get; set; }

    public bool PromoteOnReady { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public string Source { get; set; } = "upload";

    public string? GitRepository { get; set; }

    public long? GitRepositoryId { get; set; }

    public string? GitBranch { get; set; }

    public string? GitCommit { get; set; }

    public DateTimeOffset? GitPushedAt { get; set; }

    public string? GitTarget { get; set; }

    public DateTimeOffset? PromotedAt { get; set; }

    /// <summary>When an image rebuild after an instance restore was queued (spec 0092, AC-18); null when none is queued or running.</summary>
    public DateTimeOffset? RebuildQueuedAt { get; set; }
}

/// <summary>A <c>sites.build_logs</c> row: one line of a <c>nextjs</c> deployment's build (spec 0082, AC-7).</summary>
internal sealed class BuildLogRecord
{
    public Guid DeploymentId { get; set; }

    public int Seq { get; set; }

    public Guid ProjectId { get; set; }

    public short Stream { get; set; }

    public string Text { get; set; } = "";

    public DateTimeOffset At { get; set; }
}

/// <summary>A <c>sites.deployment_files</c> row: one path of a deployment and its blob.</summary>
internal sealed class DeploymentFileRecord
{
    public Guid DeploymentId { get; set; }

    public Guid ProjectId { get; set; }

    public string Path { get; set; } = "";

    public byte[] Sha256 { get; set; } = [];

    public long Size { get; set; }
}

/// <summary>A <c>sites.blobs</c> row: one stored file of a site, by its SHA-256.</summary>
internal sealed class BlobRecord
{
    public Guid SiteId { get; set; }

    public Guid ProjectId { get; set; }

    public byte[] Sha256 { get; set; } = [];

    public long Size { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class SitesDbContextDesignTimeFactory : IDesignTimeDbContextFactory<SitesDbContext>
{
    public SitesDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SitesDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, SitesDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
