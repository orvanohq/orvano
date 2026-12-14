using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Orvano.Infrastructure.Database;

namespace Orvano.Modules.Usage.Persistence;

/// <summary>
/// The <c>usage</c> schema (spec 0084, "Data model"): <c>usage.hours</c> and <c>usage.gauges</c>, both behind the
/// project wall. The module only adds and replaces counts with upserts, so this context has no entities: the baseline
/// migration <c>InitialUsage</c> creates the tables with hand written SQL, and the module reads and writes them with plain
/// Npgsql (<see cref="UsageSql"/>).
/// </summary>
internal sealed class UsageDbContext(DbContextOptions<UsageDbContext> options) : OrvanoDbContext(options)
{
    public const string Schema = "usage";

    public const string HoursTable = "hours";

    public const string GaugesTable = "gauges";

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.HasDefaultSchema(Schema);
}

/// <summary>Lets <c>dotnet ef</c> build the context without starting the host. The connection string is a placeholder.</summary>
internal sealed class UsageDbContextDesignTimeFactory : IDesignTimeDbContextFactory<UsageDbContext>
{
    public UsageDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<UsageDbContext>()
            .UseNpgsql("Host=localhost;Database=orvano_design;Username=design;Password=design",
                npgsql => npgsql.MigrationsHistoryTable(OrvanoDbContextOptions.HistoryTable, UsageDbContext.Schema))
            .UseSnakeCaseNamingConvention()
            .Options);
}
