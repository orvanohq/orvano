using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;

namespace Orvano.Modules.Logs.Persistence;

/// <summary>
/// The <c>logs</c> schema (spec 0065, "Data model"): one day partitioned table, <c>logs.entries</c>, behind the project
/// wall. EF Core cannot describe a partitioned table, so this context has no entities: the baseline migration
/// <c>InitialLogs</c> creates the table with hand written SQL, and the module reads and writes it with plain Npgsql
/// (<see cref="LogsSql"/>).
/// </summary>
internal sealed class LogsDbContext(DbContextOptions<LogsDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "logs";

    public const string Table = "entries";

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.HasDefaultSchema(Schema);
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class LogsDbContextDesignTimeFactory : IDesignTimeDbContextFactory<LogsDbContext>
{
    public LogsDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<LogsDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, LogsDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
