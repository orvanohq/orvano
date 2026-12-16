using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;
using Orvano.Wire;
using Orvano.Wire.Ids;

namespace Orvano.Infrastructure.Core;

/// <summary>
/// The <c>core</c> schema: the outbox, the audit log, the idempotency keys, the event pipeline (spec 0008) and the data
/// keys (spec 0009). The app login may only insert into the outbox, only insert into and read the audit log (spec 0014),
/// only read the event log and its state row, and run the pipeline functions and the audit trim; it has full rights on
/// the rest. Runtime code uses plain Npgsql, so this context exists for the
/// migrations.
/// </summary>
internal sealed class CoreDbContext(DbContextOptions<CoreDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "core";

    public static readonly IReadOnlyList<string> InsertOnlyTables = ["outbox_events"];

    /// <summary>Tables the app login may insert into and read, never change (spec 0014): the audit log.</summary>
    public static readonly IReadOnlyList<string> AppendOnlyTables = ["audit_events"];

    public static readonly IReadOnlyList<string> ReadOnlyTables = ["events", "event_log_state"];

    public static readonly IReadOnlyList<string> AppFunctions = ["relay_outbox", "trim_events", "trim_audit_events"];

    /// <summary>The shape every audit <c>diff</c> must have (spec 0014, AC-2): <c>null</c>, or exactly <c>before</c> and <c>after</c>, each an object or <c>null</c>.</summary>
    private const string AuditDiffCheck =
        "diff IS NULL OR (jsonb_typeof(diff) = 'object' AND diff ? 'before' AND diff ? 'after' AND diff - 'before' - 'after' = '{}'::jsonb " +
        "AND jsonb_typeof(diff -> 'before') IN ('object', 'null') AND jsonb_typeof(diff -> 'after') IN ('object', 'null'))";

    private const string ActorCheck = "actor_type IN ('system', 'anonymous') OR actor_id IS NOT NULL";

    // Spec 0064, AC-11: the run and depth of the function key that wrote an event, set together and only for a function actor.
    private const string CallCheck = "(call_run_id IS NULL) = (call_depth IS NULL) AND (call_depth IS NULL OR (actor_type = 'function' AND call_depth BETWEEN 1 AND 10))";

    public DbSet<OutboxEventRecord> OutboxEvents => Set<OutboxEventRecord>();

    public DbSet<AuditEventRecord> AuditEvents => Set<AuditEventRecord>();

    public DbSet<IdempotencyKeyRecord> IdempotencyKeys => Set<IdempotencyKeyRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<OutboxEventRecord>(entity =>
        {
            entity.ToTable("outbox_events", table =>
            {
                table.HasCheckConstraint("ck_outbox_events_actor", ActorCheck);
                table.HasCheckConstraint("ck_outbox_events_call", CallCheck);
                table.HasCheckConstraint("ck_outbox_events_resource", "resource IS NULL OR resource ~ '^[a-z0-9_-]{1,63}(\\.[a-z0-9_-]{1,63})?$'");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.Seq).UseIdentityAlwaysColumn();
            entity.HasIndex(e => e.Seq).IsUnique().HasDatabaseName("ix_outbox_events_seq");
            entity.Property(e => e.Type).IsRequired();
            entity.Property(e => e.ActorType).IsRequired();
            entity.Property(e => e.Payload).HasColumnType("jsonb").IsRequired();
        });

        // Spec 0008, the event pipeline. No foreign keys: the log is trimmed, and a deleted project never blocks on it.
        modelBuilder.Entity<EventLogStateRecord>(entity =>
        {
            entity.ToTable("event_log_state", table => table.HasCheckConstraint("ck_event_log_state_one_row", "id"));
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever().HasDefaultValue(true);
            entity.Property(e => e.LastPosition).HasDefaultValue(0L);
        });

        modelBuilder.Entity<EventRecord>(entity =>
        {
            entity.ToTable("events", table =>
            {
                table.HasCheckConstraint("ck_events_actor", ActorCheck);
                table.HasCheckConstraint("ck_events_call", CallCheck);
            });
            entity.HasKey(e => e.Position);
            entity.Property(e => e.Position).ValueGeneratedNever();
            entity.HasIndex(e => e.Id).IsUnique().HasDatabaseName("ux_events_id");
            entity.Property(e => e.Type).IsRequired();
            entity.Property(e => e.ActorType).IsRequired();
            entity.Property(e => e.Payload).HasColumnType("jsonb").IsRequired();
        });

        modelBuilder.Entity<EventCursorRecord>(entity =>
        {
            entity.ToTable("event_cursors");
            entity.HasKey(e => e.Consumer);
            entity.Property(e => e.Attempts).HasDefaultValue(0);
        });

        modelBuilder.Entity<DeadEventRecord>(entity =>
        {
            entity.ToTable("dead_events", table =>
            {
                table.HasCheckConstraint("ck_dead_events_actor", ActorCheck);
                table.HasCheckConstraint("ck_dead_events_call", CallCheck);
            });
            entity.HasKey(e => new { e.Consumer, e.EventId });
            entity.Property(e => e.Type).IsRequired();
            entity.Property(e => e.ActorType).IsRequired();
            entity.Property(e => e.Payload).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.Error).IsRequired();
            entity.HasIndex(e => e.FailedAt).HasDatabaseName("ix_dead_events_failed_at");
        });

        modelBuilder.Entity<ScheduleRecord>(entity =>
        {
            entity.ToTable("schedules", table =>
            {
                table.HasCheckConstraint("ck_schedules_source", "source IN ('code', 'data')");
                table.HasCheckConstraint("ck_schedules_name", "char_length(name) BETWEEN 1 AND 200");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.Name).IsRequired();
            entity.HasIndex(e => e.Name).IsUnique().HasDatabaseName("ux_schedules_name");
            entity.Property(e => e.Source).IsRequired();
            entity.Property(e => e.Cron).IsRequired();
            entity.Property(e => e.TimeZone).IsRequired().HasDefaultValue("UTC");
            entity.Property(e => e.JobKind).IsRequired();
            entity.Property(e => e.Payload).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.Enabled).HasDefaultValue(true);
            entity.HasIndex(e => e.NextRunAt).HasDatabaseName("ix_schedules_due").HasFilter("enabled AND next_run_at IS NOT NULL");
        });

        modelBuilder.Entity<JobRecord>(entity =>
        {
            entity.ToTable("jobs", table =>
            {
                table.HasCheckConstraint("ck_jobs_state", "state IN ('queued', 'running', 'dead')");
                table.HasCheckConstraint("ck_jobs_lock", "(state = 'running') = (locked_by IS NOT NULL) AND (state = 'running') = (lock_token IS NOT NULL) AND (state = 'running') = (locked_until IS NOT NULL)");
                table.HasCheckConstraint("ck_jobs_dead", "(state = 'dead') = (dead_at IS NOT NULL)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.Kind).IsRequired();
            entity.Property(e => e.Payload).HasColumnType("jsonb").IsRequired();
            entity.Property(e => e.State).IsRequired();
            entity.Property(e => e.Attempts).HasDefaultValue(0);
            entity.Property(e => e.DedupeKey).HasMaxLength(200);
            entity.Property(e => e.LastError).HasMaxLength(2000);
            entity.HasIndex(e => new { e.Kind, e.RunAt, e.Id }).HasDatabaseName("ix_jobs_ready").HasFilter("state = 'queued'");
            entity.HasIndex(e => e.LockedUntil).HasDatabaseName("ix_jobs_running").HasFilter("state = 'running'");
            entity.HasIndex(e => e.DeadAt).HasDatabaseName("ix_jobs_dead").HasFilter("state = 'dead'");
            entity.HasIndex(e => e.DedupeKey).IsUnique().HasDatabaseName("ux_jobs_dedupe_key").HasFilter("dedupe_key IS NOT NULL AND state <> 'dead'");
        });

        // Spec 0014: append only (the guard triggers are hand written in the baseline), the diff shape, and the seven
        // indexes the list reads. The action index uses COLLATE "C" and is written in the baseline as SQL; no project
        // wall, because admins read every project, and only the Audit folder names the table (AuditTableAllowListTests).
        modelBuilder.Entity<AuditEventRecord>(entity =>
        {
            entity.ToTable("audit_events", table =>
            {
                table.HasCheckConstraint("ck_audit_events_actor", "actor_type IN ('system', 'anonymous') OR actor_id IS NOT NULL");
                table.HasCheckConstraint("ck_audit_events_diff", AuditDiffCheck);
                // Spec 0080, AC-1: the MCP tool mark sits only on an agent's row.
                table.HasCheckConstraint("ck_audit_events_mcp_tool", "mcp_tool IS NULL OR (actor_type = 'agent' AND char_length(mcp_tool) BETWEEN 1 AND 100)");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.ActorType).IsRequired();
            entity.Property(e => e.Action).IsRequired();
            entity.Property(e => e.TargetType).IsRequired();
            entity.Property(e => e.Diff).HasColumnType("jsonb");
            entity.Property(e => e.Ip).HasColumnType("inet");
            entity.HasIndex(e => new { e.OccurredAt, e.Id }).IsDescending(true, true).HasDatabaseName("ix_audit_events_occurred_at_id");
            entity.HasIndex(e => new { e.ProjectId, e.OccurredAt, e.Id }).IsDescending(false, true, true).HasDatabaseName("ix_audit_events_project_id_occurred_at_id");
            entity.HasIndex(e => new { e.ActorId, e.OccurredAt, e.Id }).IsDescending(false, true, true).HasDatabaseName("ix_audit_events_actor_id_occurred_at_id").HasFilter("actor_id IS NOT NULL");
            entity.HasIndex(e => new { e.ActorType, e.OccurredAt, e.Id }).IsDescending(false, true, true).HasDatabaseName("ix_audit_events_actor_type_occurred_at_id");
            entity.HasIndex(e => new { e.TargetType, e.TargetId, e.OccurredAt, e.Id }).IsDescending(false, false, true, true).HasDatabaseName("ix_audit_events_target_occurred_at_id");
            entity.HasIndex(e => e.RequestId).HasDatabaseName("ix_audit_events_request_id").HasFilter("request_id IS NOT NULL");
            // Spec 0080, AC-1 and AC-5: the project's agent activity, newest first.
            entity.HasIndex(e => new { e.ProjectId, e.OccurredAt, e.Id }, "ix_audit_events_agent_project").IsDescending(false, true, true).HasDatabaseName("ix_audit_events_agent_project").HasFilter("actor_type = 'agent'");
        });

        // Spec 0009: one data key per project plus at most one instance row (project_id null). No project wall and no
        // foreign key: the rewrap job reads every project, and the project lives in another module's schema. Only the
        // Secrets folder names this table (SecretsAllowListTests).
        modelBuilder.Entity<DataKeyRecord>(entity =>
        {
            entity.ToTable("data_keys", table =>
            {
                table.HasCheckConstraint("ck_data_keys_wrapped_key", "octet_length(wrapped_key) = 61");
                table.HasCheckConstraint("ck_data_keys_master_key_id", "master_key_id ~ '^[0-9a-f]{16}$'");
            });
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedNever();
            entity.Property(e => e.WrappedKey).IsRequired();
            entity.Property(e => e.MasterKeyId).IsRequired();
            entity.HasIndex(e => e.ProjectId).IsUnique().AreNullsDistinct(false).HasDatabaseName("ux_data_keys_project_id");
            entity.HasIndex(e => e.MasterKeyId).HasDatabaseName("ix_data_keys_master_key_id");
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

/// <summary>A row of <c>core.outbox_events</c>. The envelope is fixed by spec 0005; spec 0008 adds <c>seq</c> and <c>resource</c>.</summary>
internal sealed class OutboxEventRecord
{
    public EventId Id { get; set; }

    public long Seq { get; set; }

    public string Type { get; set; } = "";

    public string? Resource { get; set; }

    public OrganizationId? OrganizationId { get; set; }

    public ProjectId? ProjectId { get; set; }

    public ActorType ActorType { get; set; }

    public Guid? ActorId { get; set; }

    public string Payload { get; set; } = "{}";

    public DateTimeOffset OccurredAt { get; set; }

    /// <summary>The run of the function key that wrote the event (spec 0064, AC-11), or null.</summary>
    public Guid? CallRunId { get; set; }

    /// <summary>That key's depth (spec 0064, AC-11), or null.</summary>
    public short? CallDepth { get; set; }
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

    /// <summary>The MCP tool whose in process call wrote the row (spec 0080), set only on an agent's row.</summary>
    public string? McpTool { get; set; }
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

/// <summary>
/// A row of <c>core.data_keys</c> (spec 0009): a data key wrapped by a master key. For migrations only; the Secrets
/// folder reads and writes it with plain Npgsql.
/// </summary>
internal sealed class DataKeyRecord
{
    public Guid Id { get; set; }

    public Guid? ProjectId { get; set; }

    public byte[] WrappedKey { get; set; } = [];

    public string MasterKeyId { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? RewrappedAt { get; set; }
}

/// <summary>The one row of <c>core.event_log_state</c>: the highest position the relay has given out.</summary>
internal sealed class EventLogStateRecord
{
    public bool Id { get; set; } = true;

    public long LastPosition { get; set; }
}

/// <summary>A row of <c>core.events</c>, the ordered log (spec 0008).</summary>
internal sealed class EventRecord
{
    public long Position { get; set; }

    public Guid Id { get; set; }

    public string Type { get; set; } = "";

    public string? Resource { get; set; }

    public Guid? OrganizationId { get; set; }

    public Guid? ProjectId { get; set; }

    public string ActorType { get; set; } = "";

    public Guid? ActorId { get; set; }

    public string Payload { get; set; } = "{}";

    public DateTimeOffset OccurredAt { get; set; }

    public DateTimeOffset RecordedAt { get; set; }

    /// <summary>The run of the function key that wrote the event (spec 0064, AC-11), or null.</summary>
    public Guid? CallRunId { get; set; }

    /// <summary>That key's depth (spec 0064, AC-11), or null.</summary>
    public short? CallDepth { get; set; }
}

/// <summary>A row of <c>core.event_cursors</c>: one consumer's bookmark (spec 0008).</summary>
internal sealed class EventCursorRecord
{
    public string Consumer { get; set; } = "";

    public long Position { get; set; }

    public long? SingleUntil { get; set; }

    public int Attempts { get; set; }

    public DateTimeOffset? NextAttemptAt { get; set; }

    public string? LastError { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A row of <c>core.dead_events</c>: a full copy of a parked event (spec 0008).</summary>
internal sealed class DeadEventRecord
{
    public string Consumer { get; set; } = "";

    public Guid EventId { get; set; }

    public long Position { get; set; }

    public string Type { get; set; } = "";

    public string? Resource { get; set; }

    public Guid? OrganizationId { get; set; }

    public Guid? ProjectId { get; set; }

    public string ActorType { get; set; } = "";

    public Guid? ActorId { get; set; }

    public string Payload { get; set; } = "{}";

    public DateTimeOffset OccurredAt { get; set; }

    public DateTimeOffset RecordedAt { get; set; }

    public string Error { get; set; } = "";

    public int Attempts { get; set; }

    public DateTimeOffset FailedAt { get; set; }

    /// <summary>The run of the function key that wrote the event (spec 0064, AC-11), or null.</summary>
    public Guid? CallRunId { get; set; }

    /// <summary>That key's depth (spec 0064, AC-11), or null.</summary>
    public short? CallDepth { get; set; }
}

/// <summary>A row of <c>core.schedules</c> (spec 0008).</summary>
internal sealed class ScheduleRecord
{
    public Guid Id { get; set; }

    public string Name { get; set; } = "";

    public string Source { get; set; } = "";

    public string Cron { get; set; } = "";

    public string TimeZone { get; set; } = "UTC";

    public string JobKind { get; set; } = "";

    public string Payload { get; set; } = "{}";

    public Guid? OrganizationId { get; set; }

    public Guid? ProjectId { get; set; }

    public bool Enabled { get; set; } = true;

    public DateTimeOffset? NextRunAt { get; set; }

    public DateTimeOffset? LastRunAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>A row of <c>core.jobs</c> (spec 0008).</summary>
internal sealed class JobRecord
{
    public Guid Id { get; set; }

    public string Kind { get; set; } = "";

    public string Payload { get; set; } = "{}";

    public Guid? OrganizationId { get; set; }

    public Guid? ProjectId { get; set; }

    public string State { get; set; } = "";

    public DateTimeOffset RunAt { get; set; }

    public int Attempts { get; set; }

    public Guid? LockedBy { get; set; }

    public Guid? LockToken { get; set; }

    public DateTimeOffset? LockedUntil { get; set; }

    public string? DedupeKey { get; set; }

    public string? LastError { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? DeadAt { get; set; }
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
