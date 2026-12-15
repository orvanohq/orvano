using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;

namespace Orvano.Modules.Backups.Persistence;

/// <summary>
/// The <c>backups</c> schema (spec 0092, "Data model"): <c>backups.runs</c>, <c>backups.run_projects</c> and
/// <c>backups.restores</c>. The tables are instance wide (no project wall), so every
/// project read filters by <c>project_id</c> in code. The context has no entities: the baseline migration
/// <c>InitialBackups</c> creates the tables with hand written SQL, and the module uses plain Npgsql (<see cref="BackupsSql"/>).
/// </summary>
internal sealed class BackupsDbContext(DbContextOptions<BackupsDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "backups";

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.HasDefaultSchema(Schema);
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class BackupsDbContextDesignTimeFactory : IDesignTimeDbContextFactory<BackupsDbContext>
{
    public BackupsDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<BackupsDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, BackupsDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
