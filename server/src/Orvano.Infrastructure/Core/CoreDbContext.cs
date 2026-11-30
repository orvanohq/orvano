using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Core;

/// <summary>
/// The <c>core</c> schema: the outbox, the audit log and the idempotency keys. The app login may only insert into the
/// first two, and has full rights on the third; the writers use plain Npgsql, so this context exists for the migrations.
/// </summary>
internal sealed class CoreDbContext(DbContextOptions<CoreDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "core";

    public static readonly IReadOnlyList<string> InsertOnlyTables = ["outbox_events", "audit_events"];

    public DbSet<OutboxEventRecord> OutboxEvents => Set<OutboxEventRecord>();

    public DbSet<AuditEventRecord> AuditEvents => Set<AuditEventRecord>();

    public DbSet<IdempotencyKeyRecord> IdempotencyKeys => Set<IdempotencyKeyRecord>();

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

        // Spec 0006: no project_id, so no project wall. Every statement filters by id or (scope, key), except the sweep.
        modelBuilder.Entity<IdempotencyKeyRecord>(entity =>
        {
            entity.ToTable("idempotency_keys", table => table.HasCheckConstraint("ck_idempotency_keys_state", "state IN ('started', 'committed', 'completed')"));
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.Scope).IsRequired();
            entity.Property(e => e.Key).IsRequired();
            entity.Property(e => e.RequestHash).IsRequired();
            entity.Property(e => e.State).IsRequired();
            entity.Property(e => e.ResponseHeaders).HasColumnType("jsonb");
            entity.Property(e => e.BodyWithheld).HasDefaultValue(false);
            entity.HasIndex(e => new { e.Scope, e.Key }).IsUnique();
            entity.HasIndex(e => e.ExpiresAt);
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

/// <summary>A row of <c>core.idempotency_keys</c> (spec 0006). Written with plain Npgsql by the idempotency store.</summary>
internal sealed class IdempotencyKeyRecord
{
    public Guid Id { get; set; }

    public byte[] Scope { get; set; } = [];

    public string Key { get; set; } = "";

    public byte[] RequestHash { get; set; } = [];

    public string State { get; set; } = "";

    public Guid ClaimToken { get; set; }

    public DateTimeOffset LockedUntil { get; set; }

    public int? ResponseStatus { get; set; }

    public string? ResponseHeaders { get; set; }

    public byte[]? ResponseBody { get; set; }

    public bool BodyWithheld { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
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
