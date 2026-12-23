using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;

namespace Orvano.Modules.GitHub.Persistence;

/// <summary>
/// The <c>github</c> schema (spec 0066, "Data model"): the one <c>app</c> row, the <c>manifest_flows</c> and the
/// <c>deliveries</c>. All instance level, so none sits behind the project wall. The module reads and writes them with
/// plain Npgsql (<see cref="GitHubSql"/>); this context describes the tables for the one baseline migration.
/// </summary>
internal sealed class GitHubDbContext(DbContextOptions<GitHubDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "github";

    public DbSet<AppRecord> Apps => Set<AppRecord>();

    public DbSet<ManifestFlowRecord> ManifestFlows => Set<ManifestFlowRecord>();

    public DbSet<DeliveryRecord> Deliveries => Set<DeliveryRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<AppRecord>(entity =>
        {
            entity.ToTable("app", table =>
            {
                table.HasCheckConstraint("ck_app_singleton", "id = 1");
                table.HasCheckConstraint("ck_app_app_id", "app_id > 0");
                table.HasCheckConstraint("ck_app_owner_type", "owner_type IN ('user', 'organization')");
            });
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Id).ValueGeneratedNever().HasDefaultValue((short)1);
            entity.Property(a => a.Slug).IsRequired();
            entity.Property(a => a.Name).IsRequired();
            entity.Property(a => a.Owner).IsRequired();
            entity.Property(a => a.OwnerType).IsRequired();
            entity.Property(a => a.HtmlUrl).IsRequired();
            entity.Property(a => a.ClientId).IsRequired();
            entity.Property(a => a.PrivateKey).IsRequired();
            entity.Property(a => a.WebhookSecret).IsRequired();
            entity.Property(a => a.ClientSecret).IsRequired();
        });

        modelBuilder.Entity<ManifestFlowRecord>(entity =>
        {
            entity.ToTable("manifest_flows", table =>
            {
                table.HasCheckConstraint("ck_manifest_flows_hashes", "octet_length(state_hash) = 32 AND octet_length(nonce_hash) = 32");
                table.HasCheckConstraint("ck_manifest_flows_owner", "owner IN ('user', 'organization') AND (owner = 'organization') = (organization IS NOT NULL)");
            });
            entity.HasKey(f => f.StateHash);
            entity.Property(f => f.NonceHash).IsRequired();
            entity.Property(f => f.Owner).IsRequired();
            entity.HasIndex(f => f.ExpiresAt).HasDatabaseName("ix_manifest_flows_expires_at");
        });

        modelBuilder.Entity<DeliveryRecord>(entity =>
        {
            entity.ToTable("deliveries", table =>
            {
                table.HasCheckConstraint("ck_deliveries_event", "event ~ '^[a-z_]{1,64}$'");
                table.HasCheckConstraint("ck_deliveries_body_hash", "octet_length(body_hash) = 32");
            });
            entity.HasKey(d => d.DeliveryId);
            entity.Property(d => d.DeliveryId).ValueGeneratedNever();
            entity.Property(d => d.Event).IsRequired();
            entity.Property(d => d.BodyHash).IsRequired();
            entity.HasIndex(d => d.BodyHash).IsUnique().HasDatabaseName("ux_deliveries_body_hash");
            entity.HasIndex(d => d.ReceivedAt).HasDatabaseName("ix_deliveries_received_at");
        });
    }
}

/// <summary>The one <c>github.app</c> row. The three secrets are <c>ISecretProtector</c> output only.</summary>
internal sealed class AppRecord
{
    public short Id { get; set; } = 1;

    public long AppId { get; set; }

    public string Slug { get; set; } = "";

    public string Name { get; set; } = "";

    public string Owner { get; set; } = "";

    public string OwnerType { get; set; } = "";

    public string HtmlUrl { get; set; } = "";

    public string ClientId { get; set; } = "";

    public byte[] PrivateKey { get; set; } = [];

    public byte[] WebhookSecret { get; set; } = [];

    public byte[] ClientSecret { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    public Guid CreatedBy { get; set; }
}

/// <summary>A <c>github.manifest_flows</c> row: the hashes of a started flow's state and browser nonce.</summary>
internal sealed class ManifestFlowRecord
{
    public byte[] StateHash { get; set; } = [];

    public byte[] NonceHash { get; set; } = [];

    public Guid AccountId { get; set; }

    public string Owner { get; set; } = "";

    public string? Organization { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
}

/// <summary>A <c>github.deliveries</c> row: one signed body and the ID it came with, kept so it is acted on once (spec 0101, AC-15).</summary>
internal sealed class DeliveryRecord
{
    public Guid DeliveryId { get; set; }

    public string Event { get; set; } = "";

    /// <summary>SHA-256 of the signed body.</summary>
    public byte[] BodyHash { get; set; } = [];

    public DateTimeOffset ReceivedAt { get; set; }
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class GitHubDbContextDesignTimeFactory : IDesignTimeDbContextFactory<GitHubDbContext>
{
    public GitHubDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<GitHubDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, GitHubDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
