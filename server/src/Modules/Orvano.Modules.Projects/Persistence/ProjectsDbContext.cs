using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Projects.ApiKeys;
using Orvano.Modules.Projects.Domain;
using Orvano.Modules.Projects.Members;
using Orvano.Modules.Projects.Platforms;

namespace Orvano.Modules.Projects.Persistence;

/// <summary>
/// The <c>projects</c> schema. Organizations, members and projects are not project scoped, so they carry no project
/// wall; platforms are, and do (spec 0012).
/// </summary>
internal sealed class ProjectsDbContext(DbContextOptions<ProjectsDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "projects";

    /// <summary>Written with <c>migrationBuilder.Sql</c>: EF Core cannot model an expression index.</summary>
    public const string NameIndex = "ix_projects_organization_id_lower_name";

    public DbSet<Organization> Organizations => Set<Organization>();

    public DbSet<Project> Projects => Set<Project>();

    /// <summary>Written with <c>migrationBuilder.Sql</c>: the one unique index of a platform, which also leads with <c>project_id</c>.</summary>
    public const string PlatformIdentifierIndex = "ix_platforms_project_id_type_lower_identifier";

    /// <summary>The <c>SECURITY DEFINER</c> function CORS reads every web origin through (spec 0012). Granted to the app login.</summary>
    public const string ListWebOrigins = "list_web_origins";

    /// <summary>
    /// The <c>SECURITY DEFINER</c> function the same snapshot reads every <c>ios</c> and <c>android</c> identifier through,
    /// lowercase, as app schemes for the OAuth start (spec 0025). Granted to the app login.
    /// </summary>
    public const string ListAppSchemes = "list_app_schemes";

    /// <summary>
    /// The <c>SECURITY DEFINER</c> function the key stage finds a key by the hash of its secret through (spec 0013): the
    /// one read of keys across projects. Granted to the app login; only <c>ApiKeys/Identify/</c> names it.
    /// </summary>
    public const string FindApiKey = "find_api_key";

    /// <summary>The unique index on a key's secret hash, which the lookup reads.</summary>
    public const string SecretHashIndex = "ix_api_keys_secret_hash";

    public DbSet<Member> Members => Set<Member>();

    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();

    public DbSet<Platform> Platforms => Set<Platform>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<Organization>(entity =>
        {
            entity.HasKey(o => o.Id);
            entity.Property(o => o.Id).ValueGeneratedNever();
            entity.Property(o => o.Name).IsRequired();
            entity.Property(o => o.Slug).IsRequired();
            entity.HasIndex(o => o.Slug).IsUnique();
        });

        modelBuilder.Entity<Project>(entity =>
        {
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Id).ValueGeneratedNever();
            entity.Property(p => p.Name).HasConversion(name => name.Value, value => ProjectName.FromDatabase(value)).IsRequired();
            entity.HasOne<Organization>().WithMany().HasForeignKey(p => p.OrganizationId).OnDelete(DeleteBehavior.Restrict);
        });

        // The account lives in the Auth module, so account_id is an ID only, with no foreign key (spec 0010).
        modelBuilder.Entity<Member>(entity =>
        {
            entity.ToTable("members", table => table.HasCheckConstraint("ck_members_role", "role IN ('admin', 'developer', 'viewer')"));
            entity.HasKey(m => m.Id);
            entity.Property(m => m.Id).ValueGeneratedNever();
            entity.Property(m => m.Role).HasConversion(role => role.ToName(), name => MemberRoles.FromName(name)).IsRequired();
            entity.HasOne<Organization>().WithMany().HasForeignKey(m => m.OrganizationId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(m => new { m.OrganizationId, m.AccountId }).IsUnique();
            entity.HasIndex(m => m.AccountId);
        });

        // The foreign key to projects (delete restricted) and the unique expression index are hand written in the
        // migration: EF Core would add a second index on project_id for the key, and cannot model lower(identifier).
        modelBuilder.Entity<Platform>(entity =>
        {
            entity.ToTable("platforms", table => table.HasCheckConstraint("ck_platforms_type", "type IN ('web', 'ios', 'android')"));
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Id).ValueGeneratedNever();
            entity.Property(p => p.Type).HasConversion(type => type.ToName(), name => PlatformTypes.FromName(name)).IsRequired();
            entity.Property(p => p.Name).IsRequired();
            entity.Property(p => p.Identifier).IsRequired();
        });

        // Spec 0013. The foreign keys (to projects, delete restricted; to the successor key, checked at the end of the
        // statement) are hand written in the migration, like the platforms' one: the (project_id, id) index serves both
        // the list and the project wall.
        modelBuilder.Entity<ApiKey>(entity =>
        {
            entity.ToTable("api_keys", table =>
            {
                table.HasCheckConstraint("ck_api_keys_secret_hash", "octet_length(secret_hash) = 32");
                table.HasCheckConstraint("ck_api_keys_secret_hint", "char_length(secret_hint) = 4");
                table.HasCheckConstraint("ck_api_keys_scopes", "cardinality(scopes) >= 1");
            });
            entity.HasKey(k => k.Id);
            entity.Property(k => k.Id).ValueGeneratedNever();
            entity.Property(k => k.Name).IsRequired();
            entity.Property(k => k.SecretHash).IsRequired();
            entity.Property(k => k.SecretHint).IsRequired();
            entity.Property(k => k.Scopes).IsRequired();
            entity.HasIndex(k => k.SecretHash).IsUnique().HasDatabaseName(SecretHashIndex);
            entity.HasIndex(k => new { k.ProjectId, k.Id }).HasDatabaseName("ix_api_keys_project_id_id");
        });
    }
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class ProjectsDbContextDesignTimeFactory : IDesignTimeDbContextFactory<ProjectsDbContext>
{
    public ProjectsDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<ProjectsDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, ProjectsDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
