using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Files;

namespace Orvano.Modules.Storage.Persistence;

/// <summary>
/// The <c>storage</c> schema (spec 0041, "Data model"): <c>buckets</c> and <c>files</c>, both behind the project wall.
/// File bytes live in the blob store, never here.
/// </summary>
internal sealed class StorageDbContext(DbContextOptions<StorageDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "storage";

    public DbSet<BucketRecord> Buckets => Set<BucketRecord>();

    public DbSet<FileRecord> Files => Set<FileRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<BucketRecord>(entity =>
        {
            entity.ToTable("buckets", table =>
            {
                table.HasCheckConstraint("ck_buckets_name", "name ~ '^[a-z0-9][a-z0-9_-]{0,62}$'");
                table.HasCheckConstraint("ck_buckets_max_file_size", "max_file_size > 0");
                table.HasCheckConstraint("ck_buckets_allowed_mime_types", "cardinality(allowed_mime_types) <= 100");
                table.HasCheckConstraint("ck_buckets_rules", "cardinality(rules_read) <= 50 AND cardinality(rules_create) <= 50 AND cardinality(rules_update) <= 50 AND cardinality(rules_delete) <= 50");
            });
            entity.HasKey(b => b.Id);
            entity.Property(b => b.Id).ValueGeneratedNever();
            entity.Property(b => b.Name).IsRequired();
            entity.Property(b => b.AllowedMimeTypes).IsRequired().HasDefaultValueSql("'{}'");
            entity.Property(b => b.Public).HasDefaultValue(false);

            // Spec 0043, AC-1: the bucket's rules, four normalized principal lists; empty closes the bucket under rules.
            entity.Property(b => b.RulesRead).IsRequired().HasDefaultValueSql("'{}'");
            entity.Property(b => b.RulesCreate).IsRequired().HasDefaultValueSql("'{}'");
            entity.Property(b => b.RulesUpdate).IsRequired().HasDefaultValueSql("'{}'");
            entity.Property(b => b.RulesDelete).IsRequired().HasDefaultValueSql("'{}'");
            entity.HasIndex(b => new { b.ProjectId, b.Name }).IsUnique().HasDatabaseName("ux_buckets_project_id_name");
        });

        modelBuilder.Entity<FileRecord>(entity =>
        {
            entity.ToTable("files", table =>
            {
                table.HasCheckConstraint("ck_files_name", "octet_length(name) BETWEEN 1 AND 1024");
                table.HasCheckConstraint("ck_files_size", "size >= 0");
                table.HasCheckConstraint("ck_files_sha256", "octet_length(sha256) = 32");
                table.HasCheckConstraint("ck_files_metadata", "jsonb_typeof(metadata) = 'object'");
            });
            entity.HasKey(f => f.Id);
            entity.Property(f => f.Id).ValueGeneratedNever();
            entity.Property(f => f.Name).IsRequired().UseCollation("C");
            entity.Property(f => f.MimeType).IsRequired();
            entity.Property(f => f.Sha256).IsRequired();
            entity.Property(f => f.Metadata).HasColumnType("jsonb").IsRequired().HasDefaultValueSql("'{}'::jsonb");
            entity.HasOne<BucketRecord>().WithMany().HasForeignKey(f => f.BucketId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(f => f.BlobId).IsUnique().HasDatabaseName("ux_files_blob_id");
            entity.HasIndex(f => new { f.ProjectId, f.BucketId, f.Name, f.Id }).HasDatabaseName("ix_files_project_id_bucket_id_name_id");
            // Spec 0043, AC-8: a list under the owner rule reads one owner's files of a bucket in name order.
            entity.HasIndex(f => new { f.BucketId, f.OwnerId, f.Name, f.Id }).HasDatabaseName("ix_files_bucket_id_owner_id_name_id");
        });
    }
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class StorageDbContextDesignTimeFactory : IDesignTimeDbContextFactory<StorageDbContext>
{
    public StorageDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<StorageDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, StorageDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
