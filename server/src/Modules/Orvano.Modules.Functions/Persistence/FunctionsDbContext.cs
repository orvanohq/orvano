using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;
using Orvano.Wire.Functions;
using Orvano.Wire.Ids;

namespace Orvano.Modules.Functions.Persistence;

/// <summary>
/// The <c>functions</c> schema (spec 0055, "Data model"): <c>functions</c>, their <c>builds</c> and each build's
/// <c>build_logs</c>, all behind the project wall. Sources wait on disk under <c>Functions:SourcePath</c> and images
/// live in the executor, never here. The handlers read and write with raw SQL in this context's transactions; the
/// entities exist for the model and its migration.
/// </summary>
internal sealed class FunctionsDbContext(DbContextOptions<FunctionsDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "functions";

    public const string NameIndex = "ux_functions_project_id_name";

    public DbSet<FunctionRecord> Functions => Set<FunctionRecord>();

    public DbSet<BuildRecord> Builds => Set<BuildRecord>();

    public DbSet<BuildLogRecord> BuildLogs => Set<BuildLogRecord>();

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
            });
            entity.HasKey(f => f.Id);
            entity.Property(f => f.Id).ValueGeneratedNever();
            entity.Property(f => f.Name).IsRequired();
            entity.Property(f => f.Runtime).IsRequired();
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
                table.HasCheckConstraint("ck_builds_source_format", "source_format IN ('zip', 'tar_gz')");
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
            entity.HasOne<FunctionRecord>().WithMany().HasForeignKey(b => b.FunctionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(b => b.ProjectId).HasDatabaseName("ix_builds_project_id_active").HasFilter("status IN ('queued', 'building')");
            entity.HasIndex(b => new { b.ProjectId, b.CreatedAt }).HasDatabaseName("ix_builds_project_id");
            entity.HasIndex(b => new { b.FunctionId, b.CreatedAt, b.Id }).IsDescending(false, true, true).HasDatabaseName("ix_builds_function_id_created_at");
            entity.HasIndex(b => new { b.Status, b.CreatedAt }).HasDatabaseName("ix_builds_status_created_at");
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
    }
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

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class FunctionsDbContextDesignTimeFactory : IDesignTimeDbContextFactory<FunctionsDbContext>
{
    public FunctionsDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<FunctionsDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, FunctionsDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
