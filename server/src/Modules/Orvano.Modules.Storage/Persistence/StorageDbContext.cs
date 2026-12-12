using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Storage.Buckets;
using Orvano.Modules.Storage.Files;
using Orvano.Modules.Storage.Uploads;

namespace Orvano.Modules.Storage.Persistence;

/// <summary>
/// The <c>storage</c> schema (spec 0041, "Data model"): <c>buckets</c> and <c>files</c>, and spec 0045's resumable
/// <c>uploads</c>, all behind the project wall. File bytes live in the blob store, never here. Spec 0047 adds the
/// instance wide <c>store_identity</c> (one row, no project wall) and the <c>recent_blobs</c> function for the startup
/// checks.
/// </summary>
internal sealed class StorageDbContext(DbContextOptions<StorageDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "storage";

    public DbSet<BucketRecord> Buckets => Set<BucketRecord>();

    public DbSet<FileRecord> Files => Set<FileRecord>();

    public DbSet<UploadRecord> Uploads => Set<UploadRecord>();

    /// <summary>The instance's one store identity row (spec 0047, AC-9): the app login may only read and insert it.</summary>
    public const string StoreIdentityTable = "store_identity";

    /// <summary>The newest file blobs across projects, IDs only, for the startup sample check (spec 0047, AC-10).</summary>
    public const string RecentBlobs = "recent_blobs";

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

        // Spec 0045, "Data model": a resumable upload's working state, deleted with its bucket.
        modelBuilder.Entity<UploadRecord>(entity =>
        {
            entity.ToTable("uploads", table =>
            {
                table.HasCheckConstraint("ck_uploads_creator_type", "creator_type IN ('user', 'api_key', 'agent', 'account', 'function')");
                table.HasCheckConstraint("ck_uploads_name", "octet_length(name) BETWEEN 1 AND 1024");
                table.HasCheckConstraint("ck_uploads_metadata", "jsonb_typeof(metadata) = 'object'");
                table.HasCheckConstraint("ck_uploads_length", "length >= 0");
                table.HasCheckConstraint("ck_uploads_received", "received >= 0 AND received <= length");
                table.HasCheckConstraint("ck_uploads_state", "state IN ('receiving', 'finished')");
                table.HasCheckConstraint("ck_uploads_file_id", "(state = 'finished') = (file_id IS NOT NULL)");
            });
            entity.HasKey(u => u.Id);
            entity.Property(u => u.Id).ValueGeneratedNever();
            entity.Property(u => u.CreatorType).IsRequired();
            entity.Property(u => u.Name).IsRequired().UseCollation("C");
            entity.Property(u => u.Metadata).HasColumnType("jsonb").IsRequired().HasDefaultValueSql("'{}'::jsonb");
            entity.Property(u => u.Received).HasDefaultValue(0L);
            entity.Property(u => u.State).IsRequired();
            entity.Ignore(u => u.IsFinished);
            entity.HasOne<BucketRecord>().WithMany().HasForeignKey(u => u.BucketId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(u => u.ProjectId).HasDatabaseName("ix_uploads_project_id");
            entity.HasIndex(u => u.BucketId).HasDatabaseName("ix_uploads_bucket_id");
            entity.HasIndex(u => new { u.ProjectId, u.CreatorType, u.CreatorId }).HasFilter("state = 'receiving'").HasDatabaseName("ix_uploads_receiving_creator");
            entity.HasIndex(u => u.ExpiresAt).HasDatabaseName("ix_uploads_expires_at");
        });

        // Spec 0047, "Data model": one row, made at the first startup; ties an S3 bucket's marker to this database.
        modelBuilder.Entity<StoreIdentityRecord>(entity =>
        {
            entity.ToTable(StoreIdentityTable, table => table.HasCheckConstraint("ck_store_identity_singleton", "singleton"));
            entity.HasKey(i => i.Singleton);
            entity.Property(i => i.Singleton).HasDefaultValue(true).ValueGeneratedNever();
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

/// <summary>The <c>storage.store_identity</c> row (spec 0047): read and written with raw SQL by <c>StoreCheck</c> only.</summary>
internal sealed class StoreIdentityRecord
{
    public bool Singleton { get; set; } = true;

    public Guid Id { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
