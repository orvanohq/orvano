using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;
using Orvano.Modules.Projects.Domain;

namespace Orvano.Modules.Projects.Persistence;

/// <summary>The <c>projects</c> schema. Organizations and projects are not project scoped, so they carry no project wall.</summary>
internal sealed class ProjectsDbContext(DbContextOptions<ProjectsDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "projects";

    /// <summary>Written with <c>migrationBuilder.Sql</c>: EF Core cannot model an expression index.</summary>
    public const string NameIndex = "ix_projects_organization_id_lower_name";

    public DbSet<Organization> Organizations => Set<Organization>();

    public DbSet<Project> Projects => Set<Project>();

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
