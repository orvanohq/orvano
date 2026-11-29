using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Core;

/// <summary>
/// The <c>core</c> schema: the outbox and the audit log. The app login may only insert into both tables; the writers
/// use plain Npgsql, so this context exists for the migrations.
/// </summary>
internal sealed class CoreDbContext(DbContextOptions<CoreDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "core";

    public static readonly IReadOnlyList<string> InsertOnlyTables = ["outbox_events", "audit_events"];

    public DbSet<OutboxEventRecord> OutboxEvents => Set<OutboxEventRecord>();

    public DbSet<AuditEventRecord> AuditEvents => Set<AuditEventRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<OutboxEventRecord>(entity =>
        {
            entity.ToTable("outbox_events", table => table.HasCheckConstraint("ck_outbox_events_actor", "actor_type = 'system' OR actor_id IS NOT NULL"));
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.Type).IsRequired();
            entity.Property(e => e.ActorType).IsRequired();
            entity.Property(e => e.Payload).HasColumnType("jsonb").IsRequired();
        });

        modelBuilder.Entity<AuditEventRecord>(entity =>
        {
            entity.ToTable("audit_events", table => table.HasCheckConstraint("ck_audit_events_actor", "actor_type = 'system' OR actor_id IS NOT NULL"));
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.ActorType).IsRequired();
            entity.Property(e => e.Action).IsRequired();
            entity.Property(e => e.TargetType).IsRequired();
            entity.Property(e => e.Diff).HasColumnType("jsonb");
            entity.Property(e => e.Ip).HasColumnType("inet");
        });
    }
}

/// <summary>A row of <c>core.outbox_events</c>. The envelope is fixed by spec 0005.</summary>
internal sealed class OutboxEventRecord
{
    public EventId Id { get; set; }

    public string Type { get; set; } = "";

    public OrganizationId? OrganizationId { get; set; }

    public ProjectId? ProjectId { get; set; }

    public ActorType ActorType { get; set; }

    public Guid? ActorId { get; set; }

    public string Payload { get; set; } = "{}";

    public DateTimeOffset OccurredAt { get; set; }
}

/// <summary>A row of <c>core.audit_events</c>.</summary>
internal sealed class AuditEventRecord
{
    public AuditEventId Id { get; set; }

    public OrganizationId? OrganizationId { get; set; }

    public ProjectId? ProjectId { get; set; }

    public ActorType ActorType { get; set; }

    public Guid? ActorId { get; set; }

    public string? ActorName { get; set; }

    public string Action { get; set; } = "";

    public string TargetType { get; set; } = "";

    public string? TargetId { get; set; }

    public string? Diff { get; set; }

    public IPAddress? Ip { get; set; }

    public RequestId? RequestId { get; set; }

    public DateTimeOffset OccurredAt { get; set; }
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class CoreDbContextDesignTimeFactory : IDesignTimeDbContextFactory<CoreDbContext>
{
    public CoreDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<CoreDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, CoreDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
