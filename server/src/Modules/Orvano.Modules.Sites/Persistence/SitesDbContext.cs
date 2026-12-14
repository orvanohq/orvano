using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;

namespace Orvano.Modules.Sites.Persistence;

/// <summary>
/// The <c>sites</c> schema (spec 0076, "Data model"): <c>sites</c>, <c>deployments</c>, <c>deployment_files</c> and
/// <c>blobs</c>, every table behind the project wall. The module reads and writes them with plain Npgsql
/// (<see cref="SitesSql"/>); this context describes the tables for the one baseline migration, whose hand written part
/// adds the wall, the pointers' composite foreign keys and <c>sites.find_route</c>.
/// </summary>
internal sealed class SitesDbContext(DbContextOptions<SitesDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "sites";

    /// <summary>The one instance wide unique index on site names (AC-2).</summary>
    public const string NameIndex = "ux_sites_name";

    /// <summary>The route lookup function the host branch runs (AC-10), granted to the app login.</summary>
    public const string FindRoute = "find_route";

    public DbSet<SiteRecord> Sites => Set<SiteRecord>();

    public DbSet<DeploymentRecord> Deployments => Set<DeploymentRecord>();

    public DbSet<DeploymentFileRecord> DeploymentFiles => Set<DeploymentFileRecord>();

    public DbSet<BlobRecord> Blobs => Set<BlobRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<SiteRecord>(entity =>
        {
            entity.ToTable("sites", table =>
            {
                table.HasCheckConstraint("ck_sites_name", "name ~ '^[a-z0-9]([a-z0-9-]{0,28}[a-z0-9])?$' AND position('--' in name) = 0");
                table.HasCheckConstraint("ck_sites_env", "jsonb_typeof(env_production) = 'object' AND jsonb_typeof(env_preview) = 'object'");
            });
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Id).ValueGeneratedNever();
            entity.Property(s => s.Name).IsRequired();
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
                table.HasCheckConstraint("ck_deployments_file_count", "file_count >= 1 AND total_bytes >= 0");
            });
            entity.HasKey(d => d.Id);
            entity.Property(d => d.Id).ValueGeneratedNever();
            entity.Property(d => d.ArchiveFormat).IsRequired();
            entity.Property(d => d.ActorType).IsRequired();
            entity.HasOne<SiteRecord>().WithMany().HasForeignKey(d => d.SiteId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(d => d.ProjectId).HasDatabaseName("ix_deployments_project_id");
            entity.HasIndex(d => new { d.SiteId, d.CreatedAt, d.Id }).IsDescending(false, true, true).HasDatabaseName("ix_deployments_site_id_created_at");
            entity.HasIndex(d => new { d.SiteId, d.Id }).IsUnique().HasDatabaseName("ux_deployments_site_id_id");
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
    }
}

/// <summary>A <c>sites.sites</c> row.</summary>
internal sealed class SiteRecord
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public string Name { get; set; } = "";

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
