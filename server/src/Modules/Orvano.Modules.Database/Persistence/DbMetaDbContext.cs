using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;

namespace Orvano.Modules.Database.Persistence;

/// <summary>
/// The <c>db_meta</c> schema (spec 0028, "Data model"). The module reads and writes it with plain Npgsql
/// (<see cref="DbMetaSql"/>), mostly inside a tenant transaction's platform callback; this context describes the tables
/// for the one baseline migration. Every table has a <c>project_id</c> and takes the project wall. Spec 0094 adds
/// <c>databases</c>, a project's databases other than <c>default</c>, and keys a schema document and a migration by
/// database.
/// </summary>
internal sealed class DbMetaDbContext(DbContextOptions<DbMetaDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "db_meta";

    /// <summary>The unique index on a project's database names (spec 0094, AC-4).</summary>
    public const string DatabaseNameIndex = "ux_databases_project_id_name";

    /// <summary>The names a database other than <c>default</c> may never take (spec 0094, AC-2), as the check writes them.</summary>
    public const string NameCheck =
        "name ~ '^[a-z][a-z0-9_]{0,31}$' AND name !~ '^(orvano_|pg_)' "
        + "AND name NOT IN ('default', 'databases', 'backups', 'restores', 'tables', 'migrations', 'schema', 'transactions', 'types', 'sql')";

    public DbSet<DatabaseRow> Databases => Set<DatabaseRow>();

    public DbSet<SchemaRow> Schemas => Set<SchemaRow>();

    public DbSet<MigrationRow> Migrations => Set<MigrationRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<DatabaseRow>(entity =>
        {
            entity.ToTable("databases", table =>
            {
                table.HasCheckConstraint("ck_databases_name", NameCheck);
                table.HasCheckConstraint("ck_databases_type", "type IN ('postgres')");
                table.HasCheckConstraint("ck_databases_not_default", "id <> project_id");
            });
            entity.HasKey(d => d.Id);
            entity.Property(d => d.Id).ValueGeneratedNever();
            entity.Property(d => d.Name).IsRequired();
            entity.Property(d => d.Type).IsRequired();
            entity.Property(d => d.CreatedByType).IsRequired();
            entity.HasIndex(d => new { d.ProjectId, d.Name }).IsUnique().HasDatabaseName(DatabaseNameIndex);
        });

        modelBuilder.Entity<SchemaRow>(entity =>
        {
            entity.ToTable("schemas", table => table.HasCheckConstraint("ck_schemas_version", "version >= 0"));
            entity.HasKey(s => s.DatabaseId);
            entity.Property(s => s.DatabaseId).ValueGeneratedNever();
            entity.HasIndex(s => s.ProjectId).HasDatabaseName("ix_schemas_project_id");
            entity.Property(s => s.Document).HasColumnType("json").IsRequired();
        });

        modelBuilder.Entity<MigrationRow>(entity =>
        {
            entity.ToTable("migrations", table =>
            {
                table.HasCheckConstraint("ck_migrations_status", "status IN ('planned', 'applied')");
                table.HasCheckConstraint("ck_migrations_applied",
                    "(status = 'applied') = (version IS NOT NULL AND applied_at IS NOT NULL AND applied_by_type IS NOT NULL)");
                table.HasCheckConstraint("ck_migrations_description", "description IS NULL OR char_length(description) BETWEEN 1 AND 200");
                table.HasCheckConstraint("ck_migrations_base_version", "base_version >= 0");
                table.HasCheckConstraint("ck_migrations_version", "version IS NULL OR version = base_version + 1");
                table.HasCheckConstraint("ck_migrations_approval", "approval_id IS NULL OR status = 'applied'");
            });
            entity.HasKey(m => m.Id);
            entity.Property(m => m.Id).ValueGeneratedNever();
            entity.Property(m => m.Status).IsRequired();
            entity.Property(m => m.Operations).HasColumnType("json").IsRequired();
            entity.Property(m => m.Statements).IsRequired();
            entity.Property(m => m.Warnings).HasColumnType("json").IsRequired();
            entity.Property(m => m.Confirm).IsRequired();
            entity.Property(m => m.Tables).IsRequired();
            entity.Property(m => m.PlannedByType).IsRequired();
            entity.HasIndex(m => new { m.ProjectId, m.DatabaseId, m.CreatedAt, m.Id })
                .IsDescending(false, false, true, true)
                .HasDatabaseName("ix_migrations_project_id_database_id_created_at_id");
            entity.HasIndex(m => new { m.ProjectId, m.DatabaseId })
                .HasFilter("status = 'planned'")
                .HasDatabaseName("ix_migrations_project_id_database_id_planned");
            entity.HasIndex(m => m.ExpiresAt)
                .HasFilter("status = 'planned'")
                .HasDatabaseName("ix_migrations_expires_at_planned");
        });
    }
}

/// <summary>One database of a project other than <c>default</c>, in <c>db_meta.databases</c> (spec 0094).</summary>
internal sealed class DatabaseRow
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public required string Name { get; set; }

    public required string Type { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public required string CreatedByType { get; set; }

    public Guid? CreatedById { get; set; }
}

/// <summary>One database's schema document in <c>db_meta.schemas</c> (the default database's ID is its project's GUID).</summary>
internal sealed class SchemaRow
{
    public Guid DatabaseId { get; set; }

    public Guid ProjectId { get; set; }

    public int Version { get; set; }

    public required string Document { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>One migration in <c>db_meta.migrations</c>: planned, or applied for good.</summary>
internal sealed class MigrationRow
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public Guid DatabaseId { get; set; }

    public required string Status { get; set; }

    public string? Description { get; set; }

    public required string Operations { get; set; }

    public required string[] Statements { get; set; }

    public required string Warnings { get; set; }

    public required string[] Confirm { get; set; }

    public required string[] Tables { get; set; }

    public int BaseVersion { get; set; }

    public int? Version { get; set; }

    public required string PlannedByType { get; set; }

    public Guid? PlannedById { get; set; }

    public string? PlannedByName { get; set; }

    public string? AppliedByType { get; set; }

    public Guid? AppliedById { get; set; }

    public string? AppliedByName { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? AppliedAt { get; set; }

    /// <summary>The approval this migration was applied under (spec 0061), or null for a direct apply.</summary>
    public Guid? ApprovalId { get; set; }
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class DbMetaDbContextDesignTimeFactory : IDesignTimeDbContextFactory<DbMetaDbContext>
{
    public DbMetaDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<DbMetaDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, DbMetaDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
