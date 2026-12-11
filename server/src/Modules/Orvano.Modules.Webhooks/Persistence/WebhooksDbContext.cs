using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;

namespace Orvano.Modules.Webhooks.Persistence;

/// <summary>
/// The <c>webhooks</c> schema (spec 0057, "Data model"): <c>endpoints</c> and <c>messages</c>, both behind the project
/// wall. The module reads and writes them with plain Npgsql (<see cref="WebhooksSql"/>); this context describes the
/// tables for the one baseline migration.
/// </summary>
internal sealed class WebhooksDbContext(DbContextOptions<WebhooksDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "webhooks";

    public DbSet<EndpointRow> Endpoints => Set<EndpointRow>();

    public DbSet<MessageRow> Messages => Set<MessageRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<EndpointRow>(entity =>
        {
            entity.ToTable("endpoints", table =>
            {
                table.HasCheckConstraint("ck_endpoints_url", "char_length(url) BETWEEN 1 AND 2048");
                table.HasCheckConstraint("ck_endpoints_events", "cardinality(events) BETWEEN 1 AND 50");
                table.HasCheckConstraint("ck_endpoints_description", "description IS NULL OR char_length(description) BETWEEN 1 AND 200");
                table.HasCheckConstraint("ck_endpoints_previous_secret", "(previous_secret IS NULL) = (previous_secret_expires_at IS NULL)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.Url).IsRequired();
            entity.Property(e => e.Events).IsRequired();
            entity.Property(e => e.Secret).IsRequired();
            entity.Property(e => e.Enabled).HasDefaultValue(true);
            entity.HasIndex(e => new { e.ProjectId, e.CreatedAt, e.Id })
                .IsDescending(false, true, true)
                .HasDatabaseName("ix_endpoints_project_id_created_at_id");
        });

        modelBuilder.Entity<MessageRow>(entity =>
        {
            entity.ToTable("messages", table =>
            {
                table.HasCheckConstraint("ck_messages_status", "status IN ('pending', 'succeeded', 'failed', 'canceled')");
                table.HasCheckConstraint("ck_messages_final", "(status = 'pending') = (completed_at IS NULL)");
                table.HasCheckConstraint("ck_messages_error", "error IS NULL OR error IN ('address_not_allowed', 'dns_failed', 'connect_failed', 'tls_failed', 'timeout', 'redirect', 'http_status', 'secret_unavailable', 'endpoint_disabled', 'backlog', 'internal')");
                table.HasCheckConstraint("ck_messages_response_status", "response_status IS NULL OR response_status BETWEEN 100 AND 999");
            });
            entity.HasKey(m => m.Id);
            entity.Property(m => m.Id).ValueGeneratedNever();
            entity.Property(m => m.EventType).IsRequired();
            entity.Property(m => m.Body).IsRequired();
            entity.Property(m => m.Status).IsRequired();
            entity.HasIndex(m => new { m.EndpointId, m.EventId }).IsUnique().HasDatabaseName("ux_messages_endpoint_id_event_id");
            entity.HasIndex(m => new { m.EndpointId, m.CreatedAt, m.Id })
                .IsDescending(false, true, true)
                .HasDatabaseName("ix_messages_endpoint_id_created_at_id");
            entity.HasIndex(m => new { m.EndpointId, m.CreatedAt })
                .HasFilter("status = 'pending'")
                .HasDatabaseName("ix_messages_pending");
            entity.HasIndex(m => m.CreatedAt).HasDatabaseName("ix_messages_created_at");
            entity.HasIndex(m => m.ProjectId).HasDatabaseName("ix_messages_project_id");
            entity.HasOne<EndpointRow>().WithMany().HasForeignKey(m => m.EndpointId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}

/// <summary>A row of <c>webhooks.endpoints</c>, for the migration only.</summary>
internal sealed class EndpointRow
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public required string Url { get; set; }

    public required string[] Events { get; set; }

    public string? Description { get; set; }

    public bool Enabled { get; set; }

    public required byte[] Secret { get; set; }

    public byte[]? PreviousSecret { get; set; }

    public DateTimeOffset? PreviousSecretExpiresAt { get; set; }

    public DateTimeOffset? SecretRotatedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A row of <c>webhooks.messages</c>, for the migration only.</summary>
internal sealed class MessageRow
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    public Guid EndpointId { get; set; }

    public Guid EventId { get; set; }

    public required string EventType { get; set; }

    public required string Body { get; set; }

    public required string Status { get; set; }

    public int? ResponseStatus { get; set; }

    public string? Error { get; set; }

    public int? DurationMs { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class WebhooksDbContextDesignTimeFactory : IDesignTimeDbContextFactory<WebhooksDbContext>
{
    public WebhooksDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<WebhooksDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, WebhooksDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
