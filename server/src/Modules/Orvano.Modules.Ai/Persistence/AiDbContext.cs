using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Ai.AgentTokens;

namespace Orvano.Modules.Ai.Persistence;

/// <summary>
/// The <c>ai</c> schema (spec 0033, "Data model"): <c>agent_tokens</c>, behind the project wall. The two reads across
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

    public DbSet<AgentToken> AgentTokens => Set<AgentToken>();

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
    }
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
