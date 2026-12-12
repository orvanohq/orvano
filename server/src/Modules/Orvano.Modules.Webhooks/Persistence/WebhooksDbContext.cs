using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;

namespace Orvano.Modules.Webhooks.Persistence;

/// <summary>
/// The <c>webhooks</c> schema (spec 0057 and spec 0058, "Data model"): <c>endpoints</c>, <c>messages</c> and
/// <c>attempts</c>, all behind the project wall. The module reads and writes them with plain Npgsql (<see cref="WebhooksSql"/>); this context describes the
/// tables for the one baseline migration.
/// </summary>
internal sealed class WebhooksDbContext(DbContextOptions<WebhooksDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "webhooks";

    public DbSet<EndpointRow> Endpoints => Set<EndpointRow>();

    public DbSet<MessageRow> Messages => Set<MessageRow>();

    public DbSet<AttemptRow> Attempts => Set<AttemptRow>();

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
                table.HasCheckConstraint("ck_endpoints_disabled_reason", "disabled_reason IS NULL OR (disabled_reason = 'failing' AND NOT enabled AND disabled_at IS NOT NULL)");
                table.HasCheckConstraint("ck_endpoints_dispatch", "(dispatch_until IS NULL) = (dispatch_token IS NULL)");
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
                table.HasCheckConstraint("ck_messages_status", "status IN ('pending', 'retrying', 'succeeded', 'failed', 'canceled')");
                table.HasCheckConstraint("ck_messages_final", "(status IN ('pending', 'retrying')) = (completed_at IS NULL)");
                table.HasCheckConstraint("ck_messages_open", "(status IN ('pending', 'retrying')) = (next_attempt_at IS NOT NULL) AND (status IN ('pending', 'retrying')) = (next_trigger IS NOT NULL)");
                table.HasCheckConstraint("ck_messages_next_trigger", "next_trigger IS NULL OR next_trigger IN ('first', 'retry', 'replay')");
                table.HasCheckConstraint("ck_messages_attempt_count", "attempt_count BETWEEN 0 AND 20");
                table.HasCheckConstraint("ck_messages_error", "error IS NULL OR error IN ('address_not_allowed', 'dns_failed', 'connect_failed', 'tls_failed', 'timeout', 'redirect', 'http_status', 'secret_unavailable', 'endpoint_disabled', 'backlog', 'internal')");
                table.HasCheckConstraint("ck_messages_response_status", "response_status IS NULL OR response_status BETWEEN 100 AND 999");
            });
            entity.HasKey(m => m.Id);
            entity.Property(m => m.Id).ValueGeneratedNever();
            entity.Property(m => m.EventType).IsRequired();
            entity.Property(m => m.Body).IsRequired();
            entity.Property(m => m.Status).IsRequired();
            entity.Property(m => m.Test).HasDefaultValue(false);
            entity.Property(m => m.AttemptCount).HasDefaultValue(0);
            entity.HasIndex(m => new { m.EndpointId, m.EventId }).IsUnique().HasDatabaseName("ux_messages_endpoint_id_event_id");
            entity.HasIndex(m => new { m.EndpointId, m.CreatedAt, m.Id })
                .IsDescending(false, true, true)
                .HasDatabaseName("ix_messages_endpoint_id_created_at_id");
            entity.HasIndex(m => new { m.EndpointId, m.NextAttemptAt })
                .HasFilter("status IN ('pending', 'retrying')")
                .HasDatabaseName("ix_messages_open");
            entity.HasIndex(m => m.CompletedAt)
                .HasFilter("status IN ('succeeded', 'failed', 'canceled')")
                .HasDatabaseName("ix_messages_completed_at");
            entity.HasIndex(m => new { m.EndpointId, m.CreatedAt })
                .HasFilter("test")
                .HasDatabaseName("ix_messages_tests");
            entity.HasIndex(m => m.ProjectId).HasDatabaseName("ix_messages_project_id");
            entity.HasOne<EndpointRow>().WithMany().HasForeignKey(m => m.EndpointId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AttemptRow>(entity =>
        {
            entity.ToTable("attempts", table =>
            {
                table.HasCheckConstraint("ck_attempts_number", "number BETWEEN 1 AND 20");
                table.HasCheckConstraint("ck_attempts_trigger", "trigger IN ('first', 'retry', 'replay')");
                table.HasCheckConstraint("ck_attempts_status", "status IN ('succeeded', 'failed')");
                table.HasCheckConstraint("ck_attempts_error", "error IS NULL OR error IN ('address_not_allowed', 'dns_failed', 'connect_failed', 'tls_failed', 'timeout', 'redirect', 'http_status', 'secret_unavailable')");
                table.HasCheckConstraint("ck_attempts_response_status", "response_status IS NULL OR response_status BETWEEN 100 AND 999");
                table.HasCheckConstraint("ck_attempts_response_body", "response_body IS NULL OR char_length(response_body) <= 4096");
                table.HasCheckConstraint("ck_attempts_withheld", "NOT response_withheld OR (response_headers IS NULL AND response_body IS NULL)");
            });
            entity.HasKey(a => new { a.MessageId, a.Number });
            entity.Property(a => a.Trigger).IsRequired();
            entity.Property(a => a.Status).IsRequired();
            entity.Property(a => a.RequestUrl).IsRequired();
            entity.Property(a => a.RequestHeaders).IsRequired().HasColumnType("jsonb");
            entity.Property(a => a.ResponseHeaders).HasColumnType("jsonb");
            entity.HasIndex(a => a.ProjectId).HasDatabaseName("ix_attempts_project_id");
            entity.HasOne<MessageRow>().WithMany().HasForeignKey(a => a.MessageId).OnDelete(DeleteBehavior.Cascade);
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

    public string? DisabledReason { get; set; }

    public DateTimeOffset? DisabledAt { get; set; }

    public DateTimeOffset? DisabledNotifiedAt { get; set; }

    public DateTimeOffset? FailingSince { get; set; }

    public DateTimeOffset HealthResetAt { get; set; }

    public DateTimeOffset? DispatchUntil { get; set; }

    public Guid? DispatchToken { get; set; }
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

    public bool Test { get; set; }

    public int AttemptCount { get; set; }

    public DateTimeOffset? NextAttemptAt { get; set; }

    public string? NextTrigger { get; set; }

    public DateTimeOffset? SendingUntil { get; set; }
}

/// <summary>A row of <c>webhooks.attempts</c>, for the migration only.</summary>
internal sealed class AttemptRow
{
    public Guid MessageId { get; set; }

    public Guid ProjectId { get; set; }

    public int Number { get; set; }

    public required string Trigger { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public int? DurationMs { get; set; }

    public required string Status { get; set; }

    public int? ResponseStatus { get; set; }

    public string? Error { get; set; }

    public required string RequestUrl { get; set; }

    public required string RequestHeaders { get; set; }

    public string? ResponseHeaders { get; set; }

    public string? ResponseBody { get; set; }

    public bool ResponseTruncated { get; set; }

    public bool ResponseWithheld { get; set; }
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
