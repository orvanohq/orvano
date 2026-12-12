using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Contracts;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Ai.AgentTokens;
using Orvano.Modules.Ai.Approvals;
using Orvano.Modules.Ai.OAuth;

namespace Orvano.Modules.Ai.Persistence;

/// <summary>
/// The <c>ai</c> schema (spec 0033, "Data model"): <c>agent_tokens</c> and, from spec 0061, <c>approvals</c>, both behind
/// the project wall; from spec 0063 the OAuth server's <c>oauth_clients</c> and <c>oauth_requests</c> (instance level, no
/// project) and <c>oauth_codes</c> (behind the wall). The reads across projects go through <see cref="FindAgentToken"/>,
/// <see cref="FindIssuerTokens"/>, <see cref="FindOAuthCode"/> and <see cref="FindIssuerCodes"/>, granted to the app login.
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

    /// <summary>
    /// The <c>SECURITY DEFINER</c> function the token endpoint finds a code's project through, by the code's hash (spec
    /// 0063, AC-21). Only <c>OAuth/</c> names it.
    /// </summary>
    public const string FindOAuthCode = "find_oauth_code";

    /// <summary>
    /// The <c>SECURITY DEFINER</c> function the ending job finds an issuer's unused codes through, across projects (spec
    /// 0063, AC-18). Only <c>AgentTokens/Ending/</c> names it.
    /// </summary>
    public const string FindIssuerCodes = "find_issuer_codes";

    /// <summary>The unique index on a token's hash, which the lookup reads.</summary>
    public const string SecretHashIndex = "ix_agent_tokens_secret_hash";

    /// <summary>The unique partial index that admits one pending approval per target and token (spec 0061).</summary>
    public const string PendingTargetIndex = "ux_approvals_pending_target";

    public DbSet<AgentToken> AgentTokens => Set<AgentToken>();

    public DbSet<Approval> Approvals => Set<Approval>();

    public DbSet<OAuthClientRow> OAuthClients => Set<OAuthClientRow>();

    public DbSet<OAuthRequestRow> OAuthRequests => Set<OAuthRequestRow>();

    public DbSet<OAuthCodeRow> OAuthCodes => Set<OAuthCodeRow>();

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
                table.HasCheckConstraint("ck_agent_tokens_authorized_at", "authorized_at <= created_at");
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

            // Spec 0063: oauth_client_id has no foreign key to the client, which the trim may delete first.
            entity.Property(t => t.OAuthClientId).HasColumnName("oauth_client_id");
        });

        // Spec 0063, "Data model". The (coalesce(last_used_at, created_at)) index for the trim is hand written in the
        // migration: EF Core models no expression index.
        modelBuilder.Entity<OAuthClientRow>(entity =>
        {
            entity.ToTable("oauth_clients", table =>
            {
                table.HasCheckConstraint("ck_oauth_clients_kind", $"kind IN ('{OAuthClientKinds.Registered}', '{OAuthClientKinds.MetadataDocument}')");
                table.HasCheckConstraint("ck_oauth_clients_name", "char_length(name) BETWEEN 1 AND 200");
                table.HasCheckConstraint("ck_oauth_clients_client_id", "char_length(client_id) BETWEEN 1 AND 512");
                table.HasCheckConstraint("ck_oauth_clients_redirect_uris", "cardinality(redirect_uris) BETWEEN 1 AND 20");
                table.HasCheckConstraint("ck_oauth_clients_fetched",
                    $"(kind = '{OAuthClientKinds.MetadataDocument}') = (metadata_fetched_at IS NOT NULL)");
            });
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Id).ValueGeneratedNever();
            entity.Property(c => c.Kind).IsRequired();
            entity.Property(c => c.ClientId).IsRequired();
            entity.Property(c => c.Name).IsRequired();
            entity.Property(c => c.RedirectUris).IsRequired();
            entity.HasIndex(c => c.ClientId).IsUnique().HasDatabaseName("ux_oauth_clients_client_id");
            entity.HasIndex(c => new { c.CreatedIp, c.CreatedAt }).HasDatabaseName("ix_oauth_clients_created_ip");
        });

        modelBuilder.Entity<OAuthRequestRow>(entity =>
        {
            entity.ToTable("oauth_requests", table =>
            {
                table.HasCheckConstraint("ck_oauth_requests_handle_hash", "octet_length(handle_hash) = 32");
                table.HasCheckConstraint("ck_oauth_requests_code_challenge", "char_length(code_challenge) BETWEEN 43 AND 128");
                table.HasCheckConstraint("ck_oauth_requests_state", "state IS NULL OR char_length(state) BETWEEN 1 AND 2048");
                table.HasCheckConstraint("ck_oauth_requests_user_agent", "user_agent IS NULL OR char_length(user_agent) <= 512");
                table.HasCheckConstraint("ck_oauth_requests_status",
                    $"status IN ('{OAuthRequestStatuses.Pending}', '{OAuthRequestStatuses.Approved}', '{OAuthRequestStatuses.Denied}')");
                table.HasCheckConstraint("ck_oauth_requests_decided",
                    $"(status = '{OAuthRequestStatuses.Pending}') = (decided_at IS NULL) AND (decided_at IS NULL) = (decided_by IS NULL)");
            });
            entity.HasKey(r => r.HandleHash);
            entity.Property(r => r.RedirectUri).IsRequired();
            entity.Property(r => r.CodeChallenge).IsRequired();
            entity.Property(r => r.RequestedScopes).IsRequired();
            entity.Property(r => r.Resource).IsRequired();
            entity.Property(r => r.Status).IsRequired();
            entity.HasOne<OAuthClientRow>().WithMany().HasForeignKey(r => r.ClientId).OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_oauth_requests_client");
            entity.HasIndex(r => r.ClientIp).HasFilter($"status = '{OAuthRequestStatuses.Pending}'").HasDatabaseName("ix_oauth_requests_pending_ip");
            entity.HasIndex(r => r.ExpiresAt).HasDatabaseName("ix_oauth_requests_expires_at");
            entity.HasIndex(r => r.ClientId).HasDatabaseName("ix_oauth_requests_client_id");
        });

        modelBuilder.Entity<OAuthCodeRow>(entity =>
        {
            entity.ToTable("oauth_codes", table =>
            {
                table.HasCheckConstraint("ck_oauth_codes_code_hash", "octet_length(code_hash) = 32");
                table.HasCheckConstraint("ck_oauth_codes_scopes", "cardinality(scopes) >= 1");
                table.HasCheckConstraint("ck_oauth_codes_name", "char_length(name) BETWEEN 1 AND 63");
                table.HasCheckConstraint("ck_oauth_codes_lifetime", "lifetime_seconds >= 300");
                table.HasCheckConstraint("ck_oauth_codes_token", "agent_token_id IS NULL OR used_at IS NOT NULL");
            });
            entity.HasKey(c => c.CodeHash);
            entity.Property(c => c.RedirectUri).IsRequired();
            entity.Property(c => c.CodeChallenge).IsRequired();
            entity.Property(c => c.Resource).IsRequired();
            entity.Property(c => c.Name).IsRequired();
            entity.Property(c => c.Scopes).IsRequired();
            entity.HasOne<OAuthClientRow>().WithMany().HasForeignKey(c => c.ClientId).OnDelete(DeleteBehavior.Cascade).HasConstraintName("fk_oauth_codes_client");
            entity.HasIndex(c => new { c.ProjectId, c.ExpiresAt }).HasDatabaseName("ix_oauth_codes_project_id");
            entity.HasIndex(c => c.IssuedBy).HasFilter("used_at IS NULL").HasDatabaseName("ix_oauth_codes_issued_by");
            entity.HasIndex(c => c.ClientId).HasDatabaseName("ix_oauth_codes_client_id");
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
