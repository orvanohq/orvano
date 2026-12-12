using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Ai.AgentTokens;
using Orvano.Modules.Ai.Approvals;

namespace Orvano.Modules.Ai.Persistence;

/// <summary>
/// The <c>ai</c> schema (spec 0033, "Data model"): <c>agent_tokens</c> and, from spec 0061, <c>approvals</c>, both behind
/// the project wall. The two reads across
/// projects go through <see cref="FindAgentToken"/> and <see cref="FindIssuerTokens"/>, granted to the app login.
/// </summary>
internal sealed class AiDbContext(DbContextOptions<AiDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "ai";

    /// <summary>
    /// The <c>SECURITY DEFINER</c> function the agent stage finds a token by the hash of its text through: the one read of
    /// tokens across projects. Only <c>AgentTokens/Identify/</c> names it.
    /// </summary>
    public const string FindAgentToken = "find_agent_token";

    /// <summary>
    /// The <c>SECURITY DEFINER</c> function the ending job finds an issuer's live tokens through, across projects. Only
    /// <c>AgentTokens/Ending/</c> names it.
    /// </summary>
    public const string FindIssuerTokens = "find_issuer_tokens";

    /// <summary>The unique index on a token's hash, which the lookup reads.</summary>
    public const string SecretHashIndex = "ix_agent_tokens_secret_hash";

    /// <summary>The unique partial index that admits one pending approval per target and token (spec 0061).</summary>
    public const string PendingTargetIndex = "ux_approvals_pending_target";

    public DbSet<AgentToken> AgentTokens => Set<AgentToken>();

    public DbSet<Approval> Approvals => Set<Approval>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        // The (coalesce(revoked_at, expires_at)) index for the trim is hand written in the migration: EF Core models no
        // expression index.
        modelBuilder.Entity<AgentToken>(entity =>
        {
            entity.ToTable("agent_tokens", table =>
            {
                table.HasCheckConstraint("ck_agent_tokens_secret_hash", "octet_length(secret_hash) = 32");
                table.HasCheckConstraint("ck_agent_tokens_secret_hint", "char_length(secret_hint) = 4");
                table.HasCheckConstraint("ck_agent_tokens_scopes", "cardinality(scopes) >= 1");
                table.HasCheckConstraint("ck_agent_tokens_name", "char_length(name) BETWEEN 1 AND 63");
                table.HasCheckConstraint("ck_agent_tokens_revoked_reason",
                    "(revoked_at IS NULL AND revoked_reason IS NULL) OR (revoked_at IS NOT NULL AND revoked_reason IN ("
                    + string.Join(", ", AgentTokenRevokeReasons.All.Select(r => $"'{r}'")) + "))");
            });
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Id).ValueGeneratedNever();
            entity.Property(t => t.Name).IsRequired();
            entity.Property(t => t.SecretHash).IsRequired();
            entity.Property(t => t.SecretHint).IsRequired();
            entity.Property(t => t.Scopes).IsRequired();
            entity.Property(t => t.DryRunOnly).HasDefaultValue(false);
            entity.HasIndex(t => t.SecretHash).IsUnique().HasDatabaseName(SecretHashIndex);
            entity.HasIndex(t => new { t.ProjectId, t.Id }).HasDatabaseName("ix_agent_tokens_project_id_id");
            entity.HasIndex(t => t.IssuedBy).HasFilter("revoked_at IS NULL").HasDatabaseName("ix_agent_tokens_issued_by");
        });

        // Spec 0061, "Data model". The (project_id, coalesce(decided_at, expires_at), id) index for the decided list and
        // the trim is hand written in the migration: EF Core models no expression index.
        modelBuilder.Entity<Approval>(entity =>
        {
            entity.ToTable("approvals", table =>
            {
                table.HasCheckConstraint("ck_approvals_kind", "kind IN (" + Quoted(ApprovalKinds.All) + ")");
                table.HasCheckConstraint("ck_approvals_via", "via IN ('api', 'mcp')");
                table.HasCheckConstraint("ck_approvals_title", "char_length(title) BETWEEN 1 AND 300");
                table.HasCheckConstraint("ck_approvals_reason", "reason IS NULL OR char_length(reason) BETWEEN 1 AND 500");
                table.HasCheckConstraint("ck_approvals_note", "note IS NULL OR char_length(note) BETWEEN 1 AND 500");
                table.HasCheckConstraint("ck_approvals_digest", "octet_length(digest) = 32");
                table.HasCheckConstraint("ck_approvals_status", "status IN (" + Quoted(ApprovalStatuses.Stored) + ")");
                table.HasCheckConstraint("ck_approvals_void_reason",
                    "(status = 'voided') = (void_reason IS NOT NULL) AND (void_reason IS NULL OR void_reason IN (" + Quoted(ApprovalVoidReasons.All) + "))");
                table.HasCheckConstraint("ck_approvals_decided", "(status = 'pending') = (decided_at IS NULL)");
            });
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Id).ValueGeneratedNever();
            entity.Property(a => a.Kind).IsRequired();
            entity.Property(a => a.TargetDisplayId).IsRequired();
            entity.Property(a => a.AgentName).IsRequired();
            entity.Property(a => a.Via).IsRequired();
            entity.Property(a => a.Title).IsRequired();
            entity.Property(a => a.Preview).IsRequired().HasColumnType("jsonb");
            entity.Property(a => a.Digest).IsRequired();
            entity.Property(a => a.Status).IsRequired();
            entity.HasIndex(a => new { a.ProjectId, a.Kind, a.TargetId, a.AgentTokenId })
                .IsUnique().HasFilter("status = 'pending'").HasDatabaseName(PendingTargetIndex);
            entity.HasIndex(a => new { a.ProjectId, a.Id }).HasDatabaseName("ix_approvals_project_id_id");
        });
    }

    private static string Quoted(IEnumerable<string> values) => string.Join(", ", values.Select(v => $"'{v}'"));
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class AiDbContextDesignTimeFactory : IDesignTimeDbContextFactory<AiDbContext>
{
    public AiDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AiDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, AiDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
