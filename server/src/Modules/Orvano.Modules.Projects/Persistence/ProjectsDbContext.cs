using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;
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

    public DbSet<Member> Members => Set<Member>();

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
